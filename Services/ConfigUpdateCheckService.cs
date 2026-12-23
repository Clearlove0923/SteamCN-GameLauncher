using System.Globalization;
using SteamCNGameLauncher.Models;

namespace SteamCNGameLauncher.Services;

/// <summary>配置更新检测结果状态（以磁盘上的 ACF 与占位 EXE 为准）。</summary>
public enum ConfigUpdateState
{
    /// <summary>启动方式不生成 Steam 配置，或未填写有效 AppID。</summary>
    NotApplicable,
    /// <summary>本地 ACF 与占位 EXE 和最新 public 分支信息一致。</summary>
    UpToDate,
    /// <summary>现在执行一键更新会改动 ACF 或占位 EXE。</summary>
    UpdateAvailable,
    /// <summary>版本冲突、字段不完整、网络失败等，不能自动更新。</summary>
    Unconfirmed,
}

public sealed record ConfigUpdateCheckResult(
    string PresetId,
    string PresetName,
    string AppId,
    ConfigUpdateState State,
    IReadOnlyList<string> Reasons,
    string? LatestBuildId,
    string Source,
    string? LocalBuildId = null,
    IReadOnlyList<string>? PresetReasons = null)
{
    /// <summary>保存的预设字段与最新信息不一致的原因；不影响 Steam 配置是否最新。</summary>
    public IReadOnlyList<string> PresetSyncReasons => PresetReasons ?? Array.Empty<string>();

    public bool HasPresetDrift => PresetSyncReasons.Count > 0;

    /// <summary>ACF 需要更新，或 ACF 已是最新但可通过更新同步预设记录。</summary>
    public bool CanUpdate => State == ConfigUpdateState.UpdateAvailable
        || (State == ConfigUpdateState.UpToDate && HasPresetDrift);

    /// <summary>Steam 配置文件（ACF 或占位 EXE）本身需要写入。</summary>
    public bool NeedsConfigUpdate => State == ConfigUpdateState.UpdateAvailable;
}

public sealed record ConfigUpdateCheckProgress(int Completed, int Total, ConfigUpdateCheckResult? Result);

/// <summary>
/// 配置更新检测：在内存里模拟一次「一键更新」（只读，不落盘），
/// 报告会产生变化的原因或无法执行的原因。解析与候选规则与「一键更新」完全一致。
/// </summary>
public sealed class ConfigUpdateCheckService
{
    /// <summary>同时查询的游戏数上限（与 BuildID 管理器一致）；Steam 查询每个都要建会话，串行太慢。</summary>
    public const int DefaultConcurrency = 4;

    private readonly ISteamAppInfoService _appInfoService;

    public ConfigUpdateCheckService(ISteamAppInfoService? appInfoService = null)
        => _appInfoService = appInfoService ?? new FreshSteamAppInfoService();

    public async Task<IReadOnlyList<ConfigUpdateCheckResult>> CheckAllAsync(
        IReadOnlyList<CustomManifestPreset> presets, AppSettings settings,
        IProgress<ConfigUpdateCheckProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(presets);
        cancellationToken.ThrowIfCancellationRequested();
        var results = new ConfigUpdateCheckResult[presets.Count];
        var completed = 0;
        using var gate = new SemaphoreSlim(DefaultConcurrency);
        var tasks = presets.Select(async (preset, index) =>
        {
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var result = await CheckAsync(preset, settings, cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                results[index] = result;
                // 结果按原顺序写回；进度按完成先后上报，页面逐行刷新。
                progress?.Report(new ConfigUpdateCheckProgress(
                    Interlocked.Increment(ref completed), presets.Count, result));
            }
            finally
            {
                gate.Release();
            }
        }).ToList();
        await Task.WhenAll(tasks).ConfigureAwait(false);
        return results;
    }

    public async Task<ConfigUpdateCheckResult> CheckAsync(CustomManifestPreset preset, AppSettings settings,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(preset);
        ArgumentNullException.ThrowIfNull(settings);

        var appId = (preset.AppId ?? "").Trim();
        ConfigUpdateCheckResult Make(ConfigUpdateState state, IReadOnlyList<string> reasons,
            string? latestBuildId = null, string source = "") =>
            new(preset.Id, string.IsNullOrWhiteSpace(preset.Name) ? appId : preset.Name.Trim(),
                appId, state, reasons, latestBuildId, source);

        if (!string.Equals(preset.HomeLaunchModeId, HomeLaunchModeIds.SteamCn, StringComparison.Ordinal))
            return Make(ConfigUpdateState.NotApplicable, new[] { "当前启动方式不是「Steam 玩国服」，不生成 Steam 配置文件。" });
        if (!SteamAppInfoService.TryNormalizeAppId(appId, out var normalizedAppId))
            return Make(ConfigUpdateState.NotApplicable, new[] { "未填写有效的 AppID。" });
        appId = normalizedAppId;

        var installPath = (settings.SteamInstallPath ?? "").Trim();
        var libraryPath = (settings.SteamLibraryPath ?? "").Trim();
        if (installPath.Length == 0 || libraryPath.Length == 0)
            return Make(ConfigUpdateState.Unconfirmed, new[] { "未配置 Steam 安装路径或 SteamLibrary 路径，请先到「设置」页填写。" });

        var language = string.IsNullOrWhiteSpace(preset.Language) ? "schinese" : preset.Language.Trim();
        var options = new SteamAppSelectionOptions(
            Architecture: Environment.Is64BitOperatingSystem ? "64" : "32", Language: language);
        var acfPath = Path.Combine(libraryPath, "steamapps", $"appmanifest_{appId}.acf");

        try
        {
            var resolved = await new SteamUpdateInfoResolver(_appInfoService).ResolveAsync(
                appId, Path.Combine(installPath, "appcache", "appinfo.vdf"), acfPath, options,
                cancellationToken).ConfigureAwait(false);
            var plan = SteamAutomaticUpdatePlan.Create(resolved, options, preset.ExecutableFileName ?? "");
            if (!plan.IsSuccess)
            {
                return Make(ConfigUpdateState.Unconfirmed, plan.Errors,
                    string.IsNullOrWhiteSpace(plan.Selection.BuildId) ? null : plan.Selection.BuildId.Trim(),
                    resolved.Source);
            }

            SteamAcfSnapshot? snapshot = null;
            if (File.Exists(acfPath))
            {
                var text = await File.ReadAllTextAsync(acfPath, cancellationToken).ConfigureAwait(false);
                snapshot = SteamManifestUpdateGuard.ReadSnapshot(text);
            }
            return ConfigUpdateComparer.Compare(preset, appId, snapshot,
                PlaceholderExists(libraryPath, plan), plan, resolved.Source);
        }
        catch (OperationCanceledException) { throw; }
        catch (SteamAppInfoException ex)
        {
            return Make(ConfigUpdateState.Unconfirmed, SplitLines(ex.Message));
        }
        catch (Exception ex)
        {
            return Make(ConfigUpdateState.Unconfirmed, new[] { "检测失败：" + ex.Message });
        }
    }

    internal static bool PlaceholderExists(string libraryPath, SteamAutomaticUpdatePlan plan)
    {
        var installDir = plan.Selection.InstallDirectory.Trim();
        var exeName = plan.Executable.Candidate?.Path;
        if (installDir.Length == 0 || string.IsNullOrWhiteSpace(exeName)) return false;
        var segments = exeName.Split(new[] { '/', '\\' }, StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0) return false;
        var path = Path.Combine(new[] { libraryPath, "steamapps", "common", installDir }.Concat(segments).ToArray());
        return File.Exists(path);
    }

    private static IReadOnlyList<string> SplitLines(string message) =>
        message.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}

/// <summary>纯函数比较：给定已保存预设、本机 ACF 快照与目标计划，得出检测状态与原因。</summary>
public static class ConfigUpdateComparer
{
    public static ConfigUpdateCheckResult Compare(
        CustomManifestPreset preset,
        string appId,
        SteamAcfSnapshot? snapshot,
        bool placeholderExists,
        SteamAutomaticUpdatePlan plan,
        string source)
    {
        ArgumentNullException.ThrowIfNull(preset);
        ArgumentNullException.ThrowIfNull(plan);

        var presetName = string.IsNullOrWhiteSpace(preset.Name) ? appId : preset.Name.Trim();
        var latestBuildId = string.IsNullOrWhiteSpace(plan.Selection.BuildId) ? null : plan.Selection.BuildId.Trim();
        var localBuildId = string.IsNullOrWhiteSpace(snapshot?.BuildId) ? null : snapshot!.BuildId.Trim();
        ConfigUpdateCheckResult Result(ConfigUpdateState state, IReadOnlyList<string> reasons,
            IReadOnlyList<string>? presetReasons = null) =>
            new(preset.Id, presetName, appId, state, reasons, latestBuildId, source ?? "", localBuildId,
                presetReasons ?? Array.Empty<string>());

        if (!plan.IsSuccess) return Result(ConfigUpdateState.Unconfirmed, plan.Errors);

        var latestBuildText = plan.Selection.BuildId.Trim();
        if (!ulong.TryParse(latestBuildText, NumberStyles.None, CultureInfo.InvariantCulture, out var latestBuild)
            || latestBuild == 0)
            return Result(ConfigUpdateState.Unconfirmed, new[] { "最新版本信息缺少有效的 BuildID。" });

        // A. 本机 ACF（含占位 EXE）与最新快照比较：决定 Steam 配置是否需要更新。
        var reasons = new List<string>();

        if (snapshot == null)
        {
            reasons.Add($"缺少配置文件 appmanifest_{appId}.acf");
        }
        else
        {
            if (!string.Equals(snapshot.AppId.Trim(), appId, StringComparison.Ordinal))
                return Result(ConfigUpdateState.Unconfirmed,
                    new[] { $"现有 ACF 的 AppID（{snapshot.AppId.Trim()}）不匹配，已停止比较。" });

            var localBuildText = snapshot.BuildId.Trim();
            if (!ulong.TryParse(localBuildText, NumberStyles.None, CultureInfo.InvariantCulture, out var localBuild)
                || localBuild == 0)
            {
                reasons.Add(localBuildText.Length == 0
                    ? "现有 ACF 缺少 BuildID"
                    : $"现有 ACF 的 BuildID 无效：{localBuildText}");
            }
            else if (localBuild > latestBuild)
            {
                return Result(ConfigUpdateState.Unconfirmed, new[]
                {
                    $"无法确认最新版本：现有 BuildID 为 {localBuild}，最新信息为 {latestBuild}。",
                });
            }
            else if (localBuild < latestBuild)
            {
                reasons.Add($"BuildID {localBuildText} → {latestBuildText}");
            }

            var repairParts = new List<string>();
            var targetText = snapshot.TargetBuildId.Trim();
            if (targetText.Length > 0 && targetText != "0")
            {
                if (!ulong.TryParse(targetText, NumberStyles.None, CultureInfo.InvariantCulture, out var targetBuild))
                    return Result(ConfigUpdateState.Unconfirmed, new[] { "现有 ACF 的 TargetBuildID 无效，无法安全比较版本。" });
                if (targetBuild != latestBuild)
                    return Result(ConfigUpdateState.Unconfirmed, new[]
                    {
                        $"版本信息冲突：Steam 记录的目标 BuildID 为 {targetBuild}，最新信息为 {latestBuild}。",
                    });
                repairParts.Add($"TargetBuildID={targetText}");
            }

            var flags = snapshot.StateFlags.Trim();
            if (flags.Length > 0 && !string.Equals(flags, "4", StringComparison.Ordinal))
                repairParts.Add($"StateFlags={flags}");
            var pending = ParseNonNegative(snapshot.BytesToDownload) - ParseNonNegative(snapshot.BytesDownloaded);
            if (pending > 0) repairParts.Add($"待下载 {FormatBytes(pending)}");
            if (ParseNonNegative(snapshot.StagingSize) > 0) repairParts.Add("暂存区未清空");
            if (string.Equals(snapshot.DownloadType.Trim(), "4", StringComparison.Ordinal)) repairParts.Add("DownloadType=4");
            if (repairParts.Count > 0)
                reasons.Add($"更新状态未复位（{string.Join("、", repairParts)}）");

            var drifted = CountDepotDrift(snapshot.InstalledDepots, plan.Depots.Candidates);
            if (drifted > 0) reasons.Add($"{drifted} 个 Depot Manifest 落后");
        }

        if (!placeholderExists)
        {
            var executablePath = plan.Executable.Candidate?.Path ?? "";
            reasons.Add(executablePath.Length == 0 ? "占位 EXE 不存在" : $"占位 EXE 不存在：{executablePath}");
        }

        // B. 已保存预设与目标字段比较（一键更新会回写这些字段）。
        // 预设只是 SteamCN 助手的本地记录，落后不代表 Steam 配置需要更新，因此单独列出。
        var presetReasons = new List<string>();
        var presetBuild = (preset.BuildId ?? "").Trim();
        if (!string.Equals(presetBuild, latestBuildText, StringComparison.Ordinal))
            presetReasons.Add($"预设 BuildID {(presetBuild.Length == 0 ? "未填写" : presetBuild)} → {latestBuildText}");

        var presetDepots = preset.GetEffectiveSteamDepots()
            .Select(depot => depot.DepotId.Trim() + "=" + depot.ManifestId.Trim()).ToList();
        var targetDepots = plan.Depots.Candidates
            .Select(candidate => candidate.Depot.Id.Trim() + "=" + candidate.Manifest.Trim()).ToList();
        if (!presetDepots.SequenceEqual(targetDepots, StringComparer.Ordinal))
            presetReasons.Add("预设 Depot 清单将更新");

        var presetExecutable = (preset.ExecutableFileName ?? "").Trim();
        var targetExecutable = plan.Executable.Candidate?.Path ?? "";
        if (!string.Equals(NormalizeExecutable(presetExecutable), NormalizeExecutable(targetExecutable),
                StringComparison.OrdinalIgnoreCase))
            presetReasons.Add($"预设 Steam 占位文件名将更新：{(presetExecutable.Length == 0 ? "未填写" : presetExecutable)} → {targetExecutable}");

        var presetDisplayName = (preset.GameDisplayName ?? "").Trim();
        var targetDisplayName = plan.Selection.DisplayName.Trim();
        if (!string.Equals(presetDisplayName, targetDisplayName, StringComparison.Ordinal))
            presetReasons.Add($"预设显示名称将更新：{(presetDisplayName.Length == 0 ? "未填写" : presetDisplayName)} → {targetDisplayName}");

        var presetInstallDir = (preset.InstallDir ?? "").Trim();
        var targetInstallDir = plan.Selection.InstallDirectory.Trim();
        if (!string.Equals(presetInstallDir, targetInstallDir, StringComparison.Ordinal))
            presetReasons.Add($"预设安装目录名将更新：{(presetInstallDir.Length == 0 ? "未填写" : presetInstallDir)} → {targetInstallDir}");

        return reasons.Count == 0
            ? Result(ConfigUpdateState.UpToDate, Array.Empty<string>(), presetReasons)
            : Result(ConfigUpdateState.UpdateAvailable, reasons, presetReasons);
    }

    private static int CountDepotDrift(IReadOnlyDictionary<string, string> localDepots,
        IReadOnlyList<SteamDepotCandidate> targetDepots)
    {
        var target = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var candidate in targetDepots) target[candidate.Depot.Id] = candidate.Manifest;

        var ids = new HashSet<string>(target.Keys, StringComparer.Ordinal);
        foreach (var id in localDepots.Keys) ids.Add(id);

        var drifted = 0;
        foreach (var id in ids)
        {
            var hasTarget = target.TryGetValue(id, out var targetManifest);
            var hasLocal = localDepots.TryGetValue(id, out var localManifest);
            if (!hasTarget || !hasLocal || !string.Equals(targetManifest, localManifest, StringComparison.Ordinal)) drifted++;
        }
        return drifted;
    }

    private static string NormalizeExecutable(string value) =>
        value.Length > 0 && SteamPathValidator.TryValidate(value, out _, requireExe: true)
            ? SteamPathValidator.Normalize(value)
            : value;

    private static ulong ParseNonNegative(string? value) =>
        ulong.TryParse((value ?? "").Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) ? parsed : 0;

    private static string FormatBytes(ulong bytes)
    {
        if (bytes >= 1024UL * 1024 * 1024) return $"{bytes / (1024d * 1024 * 1024):0.##} GB";
        if (bytes >= 1024UL * 1024) return $"{bytes / (1024d * 1024):0.##} MB";
        if (bytes >= 1024UL) return $"{bytes / 1024d:0.##} KB";
        return $"{bytes} B";
    }
}