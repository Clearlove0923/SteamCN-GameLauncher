using SteamCNGameLauncher.Models;

namespace SteamCNGameLauncher.Services;

public sealed record SteamConfigUpdateOutcome(
    bool Changed,
    string? BackupPath,
    int RemovedBackupCount,
    bool ExeCreated,
    CustomManifestPreset UpdatedPreset,
    string Source,
    string BuildId,
    IReadOnlyList<string> DepotIds);

/// <summary>
/// 无 UI 的「一键更新」执行器：配置更新页的单行更新与一键更新全部共用。
/// 与配置页的一键更新使用同一组底层函数与候选规则（SteamUpdateInfoResolver /
/// SteamAutomaticUpdatePlan / SteamManifestUpdateGuard / ManifestFileService）。
/// </summary>
public sealed class SteamConfigUpdateService
{
    private readonly ISteamAppInfoService _appInfoService;
    private readonly Func<CustomManifestPreset, bool> _persistPreset;
    private readonly ManifestFileService _manifestFileService;

    public SteamConfigUpdateService(
        ISteamAppInfoService? appInfoService = null,
        Func<CustomManifestPreset, bool>? persistPreset = null,
        string? backupRoot = null,
        ManifestBackupOptions? backupOptions = null)
    {
        _appInfoService = appInfoService ?? new FreshSteamAppInfoService();
        _persistPreset = persistPreset ?? (preset => CustomManifestService.Instance.Update(preset));
        _manifestFileService = new ManifestFileService(backupRoot, backupOptions);
    }

    public async Task<SteamConfigUpdateOutcome> ApplyAsync(
        CustomManifestPreset preset, AppSettings settings, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(preset);
        ArgumentNullException.ThrowIfNull(settings);

        if (!SteamAppInfoService.TryNormalizeAppId(preset.AppId ?? "", out var appId))
            throw new SteamAppInfoException("请先填写有效的正整数 AppID。");
        var installPath = (settings.SteamInstallPath ?? "").Trim();
        var libraryPath = (settings.SteamLibraryPath ?? "").Trim();
        var steamId = (settings.SteamId ?? "").Trim();
        if (installPath.Length == 0 || libraryPath.Length == 0 || steamId.Length == 0)
            throw new SteamAppInfoException("请先填写 Steam 安装路径、SteamLibrary 路径和 SteamID64。");
        if (!string.Equals(preset.HomeLaunchModeId, HomeLaunchModeIds.SteamCn, StringComparison.Ordinal))
            throw new SteamAppInfoException("当前启动方式不是「Steam 玩国服」，不生成 Steam 配置文件。");

        var language = string.IsNullOrWhiteSpace(preset.Language) ? "schinese" : preset.Language.Trim();
        var options = new SteamAppSelectionOptions(
            Architecture: Environment.Is64BitOperatingSystem ? "64" : "32", Language: language);
        var acfPath = Path.Combine(libraryPath, "steamapps", $"appmanifest_{appId}.acf");

        var resolved = await new SteamUpdateInfoResolver(_appInfoService).ResolveAsync(appId,
            Path.Combine(installPath, "appcache", "appinfo.vdf"), acfPath, options,
            cancellationToken).ConfigureAwait(false);
        var plan = SteamAutomaticUpdatePlan.Create(resolved, options, preset.ExecutableFileName ?? "");
        if (!plan.IsSuccess)
            throw new SteamAppInfoException(string.Join("\n", plan.Errors)
                + "\n已停止更新，原配置文件没有变化。");

        await SteamManifestUpdateGuard.EnsureWritableAsync(acfPath, appId, plan.Selection.BuildId, cancellationToken)
            .ConfigureAwait(false);

        var executablePath = plan.Executable.Candidate!.Path;
        if (!SteamPathValidator.TryValidate(executablePath, out var executableError, requireExe: true))
            throw new SteamAppInfoException($"Steam 占位文件名不合法：{executableError}\n原配置文件没有变化。");
        var executableFileName = SteamPathValidator.Normalize(executablePath);

        var targetDepots = plan.Depots.Candidates
            .Select(candidate => new SteamDepotConfig { DepotId = candidate.Depot.Id, ManifestId = candidate.Manifest })
            .ToList();
        var buildId = plan.Selection.BuildId.Trim();
        var displayName = plan.Selection.DisplayName.Trim();
        var installDir = plan.Selection.InstallDirectory.Trim();
        var acfContent = AcfContentBuilder.Build(new AcfParameters(
            AppId: appId,
            Depots: targetDepots,
            LauncherPath: Path.Combine(installPath, "steam.exe"),
            DisplayName: displayName,
            InstallDir: installDir,
            BuildId: buildId,
            LastOwner: steamId,
            Language: language));

        // 先验证并创建占位 EXE，再替换 ACF。若占位文件处理失败，现有 Steam
        // 配置和备份历史都不会发生变化。
        var placeholder = new SteamService(_appInfoService).EnsureGameDirAndPlaceholder(
            libraryPath, installDir, executableFileName);
        var write = await _manifestFileService.WriteWithBackupAsync(
            acfPath, acfContent, appId, (preset.BuildId ?? "").Trim(), cancellationToken, buildId).ConfigureAwait(false);

        var updated = preset.Clone();
        updated.AppId = appId;
        updated.BuildId = buildId;
        updated.SteamDepots = targetDepots.Select(depot => depot.Clone()).ToList();
        updated.DepotId = updated.SteamDepots[0].DepotId;
        updated.Manifest = updated.SteamDepots[0].ManifestId;
        updated.GameDisplayName = displayName;
        updated.InstallDir = installDir;
        updated.ExecutableFileName = executableFileName;
        updated.Language = language;
        if (!_persistPreset(updated))
            throw new IOException("配置文件已更新，但助手预设保存失败。请检查设置目录权限。");

        return new SteamConfigUpdateOutcome(
            Changed: write.Changed,
            BackupPath: write.BackupPath,
            RemovedBackupCount: write.RemovedBackupCount,
            ExeCreated: placeholder.ExeCreated,
            UpdatedPreset: updated,
            Source: resolved.Source,
            BuildId: buildId,
            DepotIds: targetDepots.Select(depot => depot.DepotId).ToList());
    }
}