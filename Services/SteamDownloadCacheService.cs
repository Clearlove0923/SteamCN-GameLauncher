using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using SteamCNGameLauncher.Models;

namespace SteamCNGameLauncher.Services;

public enum SteamDownloadCacheKind
{
    Downloading,
    Temp,
}

/// <summary>某个已保存游戏在 SteamLibrary 中残留的下载缓存条目。</summary>
public sealed record SteamDownloadCacheItem(
    string PresetId,
    string GameName,
    string AppId,
    SteamDownloadCacheKind Kind,
    string Path,
    long Bytes,
    int FileCount,
    DateTime LastWriteTimeUtc,
    bool AcfNeedsStateRepair);

public sealed record SteamDownloadCacheScanResult(
    IReadOnlyList<SteamDownloadCacheItem> Items,
    IReadOnlyList<string> Errors)
{
    public long TotalBytes => Items.Sum(item => item.Bytes);
}

public sealed record SteamDownloadCacheCleanupResult(
    int DeletedCount,
    long RemovedBytes,
    IReadOnlyList<string> Failures,
    IReadOnlyList<string> ResetAppIds,
    IReadOnlyList<string> ResetFailures,
    IReadOnlyList<string> Notices,
    IReadOnlyDictionary<string, string> WrittenConfigs);

/// <summary>
/// 只针对「已添加到 SteamCN 助手（Steam 玩国服）」的游戏扫描并清理 SteamLibrary 中的
/// steamapps\downloading\&lt;AppID&gt; 与 steamapps\temp\&lt;AppID&gt; 残留缓存，
/// 可选复位对应 ACF 中残留的下载状态（保留 BuildID 与 InstalledDepots，写入前备份）。
/// </summary>
public sealed class SteamDownloadCacheService
{
    private static readonly Regex TokenPattern = new(
        "\\G(?:\\s+|//[^\\r\\n]*|\"(?:\\\\.|[^\"\\\\])*\"|[{}])",
        RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(1));

    private static readonly Dictionary<string, string> DownloadStateResetValues =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["TargetBuildID"] = "0",
            ["StateFlags"] = "4",
            ["BytesToDownload"] = "0",
            ["BytesDownloaded"] = "0",
            ["StagingSize"] = "0",
            ["BytesToStage"] = "0",
            ["BytesStaged"] = "0",
            ["UpdateResult"] = "0",
            ["DownloadType"] = "1",
        };

    private readonly ManifestFileService _manifestFileService;

    public SteamDownloadCacheService(ManifestFileService? manifestFileService = null)
    {
        _manifestFileService = manifestFileService ?? new ManifestFileService();
    }

    public static string FormatBytes(long bytes)
    {
        if (bytes < 0) bytes = 0;
        if (bytes < 1024) return $"{bytes} B";
        double value = bytes;
        string[] units = ["KB", "MB", "GB", "TB"];
        var unit = -1;
        do
        {
            value /= 1024;
            unit++;
        } while (value >= 1024 && unit < units.Length - 1);
        return value >= 100 ? $"{value:0} {units[unit]}" : $"{value:0.##} {units[unit]}";
    }

    public SteamDownloadCacheScanResult Scan(AppSettings settings, IReadOnlyList<CustomManifestPreset> presets)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(presets);

        var errors = new List<string>();
        var steamapps = ResolveSteamApps(settings, errors);
        if (steamapps == null) return new(Array.Empty<SteamDownloadCacheItem>(), errors);

        var targets = BuildTargetMap(presets);
        var items = new List<SteamDownloadCacheItem>();
        foreach (var (appId, preset) in targets)
        {
            var acfNeedsRepair = ReadAcfNeedsStateRepair(steamapps, appId);
            var gameName = DisplayName(preset);
            foreach (var kind in new[] { SteamDownloadCacheKind.Downloading, SteamDownloadCacheKind.Temp })
            {
                var root = GetKindDirectory(steamapps, kind);
                var candidate = Path.Combine(root, appId);
                var isDirectory = Directory.Exists(candidate);
                var isFile = File.Exists(candidate);
                if (!isDirectory && !isFile) continue;

                try
                {
                    if (IsReparsePoint(candidate))
                    {
                        errors.Add($"{gameName}（AppID {appId}）的缓存目录是重解析点，已跳过：{candidate}");
                        continue;
                    }

                    long bytes;
                    int fileCount;
                    DateTime lastWriteUtc;
                    if (isDirectory)
                    {
                        if (!TryMeasureDirectory(candidate, out bytes, out fileCount, out lastWriteUtc, out var reason))
                        {
                            errors.Add($"{gameName}（AppID {appId}）的缓存目录无法安全读取，已跳过：{reason}");
                            continue;
                        }
                    }
                    else
                    {
                        var info = new FileInfo(candidate);
                        bytes = info.Length;
                        fileCount = 1;
                        lastWriteUtc = info.LastWriteTimeUtc;
                    }

                    items.Add(new SteamDownloadCacheItem(
                        preset.Id, gameName, appId, kind, candidate, bytes, fileCount, lastWriteUtc, acfNeedsRepair));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    errors.Add($"{gameName}（AppID {appId}）的缓存目录无法读取，已跳过：{ex.Message}");
                }
            }
        }

        var ordered = items
            .OrderBy(item => item.GameName, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(item => item.Kind)
            .ToList();
        return new(ordered, errors);
    }

    public async Task<SteamDownloadCacheCleanupResult> CleanupAsync(
        AppSettings settings,
        IReadOnlyList<CustomManifestPreset> presets,
        IReadOnlyList<SteamDownloadCacheItem> items,
        bool resetAcfState,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(presets);
        ArgumentNullException.ThrowIfNull(items);

        var failures = new List<string>();
        var resetAppIds = new List<string>();
        var resetFailures = new List<string>();
        var notices = new List<string>();
        var writtenConfigs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        var steamapps = ResolveSteamApps(settings, failures);
        if (steamapps == null)
            return new(0, 0, failures, resetAppIds, resetFailures, notices, writtenConfigs);

        var targets = BuildTargetMap(presets);
        var deletedCount = 0;
        long removedBytes = 0;
        var affectedAppIds = new SortedSet<string>(StringComparer.Ordinal);

        foreach (var item in items)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!SteamAppInfoService.TryNormalizeAppId(item.AppId, out var appId))
            {
                failures.Add($"AppID 无效，已跳过缓存条目：{item.Path}");
                continue;
            }
            if (!targets.TryGetValue(appId, out var preset))
            {
                failures.Add($"AppID {appId} 不在已保存的游戏列表中，已跳过：{item.Path}");
                continue;
            }

            var label = $"{DisplayName(preset)}（AppID {appId}）";
            var expected = Path.Combine(GetKindDirectory(steamapps, item.Kind), appId);
            if (!PathsEqual(item.Path, expected))
            {
                failures.Add($"{label}的缓存路径校验失败，已跳过：{item.Path}");
                continue;
            }
            var isDirectory = Directory.Exists(expected);
            var isFile = File.Exists(expected);
            if (!isDirectory && !isFile)
            {
                notices.Add($"{label}的缓存已不存在，无需删除：{expected}");
                continue;
            }
            if (IsReparsePoint(expected))
            {
                failures.Add($"{label}的缓存目录是重解析点，已跳过：{expected}");
                continue;
            }

            try
            {
                long deletedBytes;
                if (isDirectory)
                    deletedBytes = DeleteDirectoryTree(expected);
                else
                    deletedBytes = DeleteSingleFile(expected);
                deletedCount++;
                removedBytes += deletedBytes;
                affectedAppIds.Add(appId);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                failures.Add($"{label}的缓存删除失败：{ex.Message}");
            }
        }

        if (resetAcfState)
        {
            foreach (var appId in affectedAppIds)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!targets.TryGetValue(appId, out var preset)) continue;
                var label = $"{DisplayName(preset)}（AppID {appId}）";
                var acfPath = Path.Combine(steamapps, $"appmanifest_{appId}.acf");
                if (!File.Exists(acfPath))
                {
                    notices.Add($"{label}未找到 ACF，跳过复位");
                    continue;
                }

                try
                {
                    var original = await File.ReadAllTextAsync(acfPath, cancellationToken).ConfigureAwait(false);
                    SteamAcfSnapshot snapshot;
                    try { snapshot = SteamManifestUpdateGuard.ReadSnapshot(original); }
                    catch (SteamAppInfoException ex)
                    {
                        resetFailures.Add($"{label}的 ACF 格式无法识别，已跳过复位：{ex.Message}");
                        continue;
                    }
                    if (!string.Equals(snapshot.AppId, appId, StringComparison.Ordinal))
                    {
                        resetFailures.Add($"{label}的 ACF AppID 不匹配，已跳过复位");
                        continue;
                    }
                    if (!NeedsAcfDownloadStateRepair(snapshot))
                    {
                        notices.Add($"{label}的 ACF 下载状态正常，无需复位");
                        continue;
                    }

                    var resetContent = ResetAcfDownloadState(original);
                    if (string.Equals(original, resetContent, StringComparison.Ordinal))
                    {
                        notices.Add($"{label}的 ACF 未发生需要复位的字段变更");
                        continue;
                    }

                    // 复位前再次确认 ACF 没有被 Steam 或其他程序改写，避免覆盖新状态。
                    var current = await File.ReadAllTextAsync(acfPath, cancellationToken).ConfigureAwait(false);
                    if (!string.Equals(current, original, StringComparison.Ordinal))
                    {
                        resetFailures.Add($"{label}的 ACF 在清理期间发生变化，已跳过复位，请重新检测后再试");
                        continue;
                    }

                    var write = await _manifestFileService.WriteWithBackupAsync(
                        acfPath, resetContent, appId, snapshot.BuildId, cancellationToken, candidateBuildId: null)
                        .ConfigureAwait(false);
                    if (!write.Changed)
                    {
                        notices.Add($"{label}的 ACF 无需复位");
                        continue;
                    }
                    resetAppIds.Add(appId);
                    writtenConfigs[acfPath] = resetContent;
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SteamAppInfoException)
                {
                    resetFailures.Add($"{label}的 ACF 复位失败：{ex.Message}");
                }
            }
        }

        return new(deletedCount, removedBytes, failures, resetAppIds, resetFailures, notices, writtenConfigs);
    }

    /// <summary>判断 ACF 是否残留下载状态字段（与配置更新检测的“更新状态未复位”口径一致）。</summary>
    public static bool NeedsAcfDownloadStateRepair(SteamAcfSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var target = (snapshot.TargetBuildId ?? "").Trim();
        if (target.Length > 0 && target != "0") return true;
        var flags = (snapshot.StateFlags ?? "").Trim();
        if (flags.Length > 0 && !string.Equals(flags, "4", StringComparison.Ordinal)) return true;
        if (ParseSize(snapshot.BytesToDownload) > ParseSize(snapshot.BytesDownloaded)) return true;
        if (ParseSize(snapshot.StagingSize) > 0) return true;
        if (string.Equals((snapshot.DownloadType ?? "").Trim(), "4", StringComparison.Ordinal)) return true;
        return false;
    }

    /// <summary>
    /// 原地复位 ACF 顶层 AppState 的下载状态字段，不重新序列化整个文件，
    /// 保留 BuildID、InstalledDepots、格式和注释。格式异常时抛出 <see cref="SteamAppInfoException"/>。
    /// </summary>
    public static string ResetAcfDownloadState(string acf)
    {
        ArgumentNullException.ThrowIfNull(acf);
        // 先复用严格解析器校验整个 ACF 结构与 AppID，畸形文件不进入改写。
        _ = SteamManifestUpdateGuard.ReadSnapshot(acf);

        var tokens = Tokenize(acf);
        if (tokens.Count < 3 || !tokens[0].Quoted
            || !Unescape(tokens[0].Text).Equals("AppState", StringComparison.OrdinalIgnoreCase)
            || tokens[1].Text != "{")
            throw InvalidAcf();

        var replacements = new List<(int Start, int Length, string Value)>();
        var index = 2;
        while (index < tokens.Count)
        {
            var token = tokens[index];
            if (token.Text == "}")
            {
                index++;
                break;
            }
            if (!token.Quoted || index + 1 >= tokens.Count) throw InvalidAcf();
            var key = Unescape(token.Text);
            var next = tokens[++index];
            if (next.Text == "{")
            {
                var depth = 1;
                index++;
                while (index < tokens.Count && depth > 0)
                {
                    if (tokens[index].Text == "{") depth++;
                    else if (tokens[index].Text == "}") depth--;
                    index++;
                }
                if (depth != 0) throw InvalidAcf();
                continue;
            }
            if (!next.Quoted) throw InvalidAcf();
            if (DownloadStateResetValues.TryGetValue(key, out var resetValue))
                replacements.Add((next.Start, next.Length, "\"" + resetValue + "\""));
            index++;
        }
        if (index != tokens.Count) throw InvalidAcf();

        if (replacements.Count == 0) return acf;
        var builder = new StringBuilder(acf.Length + 16);
        var cursor = 0;
        foreach (var (start, length, value) in replacements.OrderBy(item => item.Start))
        {
            builder.Append(acf, cursor, start - cursor);
            builder.Append(value);
            cursor = start + length;
        }
        builder.Append(acf, cursor, acf.Length - cursor);
        return builder.ToString();
    }

    private static List<VdfToken> Tokenize(string text)
    {
        var tokens = new List<VdfToken>();
        for (var position = 0; position < text.Length;)
        {
            var match = TokenPattern.Match(text, position);
            if (!match.Success) throw InvalidAcf();
            position += match.Length;
            var value = match.Value;
            if (string.IsNullOrWhiteSpace(value) || value.StartsWith("//", StringComparison.Ordinal)) continue;
            tokens.Add(new VdfToken(value, value.StartsWith('"'), match.Index, match.Length));
        }
        return tokens;
    }

    private static string Unescape(string quotedToken)
    {
        if (quotedToken.Length < 2) return quotedToken;
        return quotedToken[1..^1].Replace("\\\"", "\"").Replace("\\\\", "\\");
    }

    private static SteamAppInfoException InvalidAcf() =>
        new("现有 ACF 格式无法识别，无法安全复位下载状态。原配置未修改。");

    private static Dictionary<string, CustomManifestPreset> BuildTargetMap(IReadOnlyList<CustomManifestPreset> presets)
    {
        var targets = new Dictionary<string, CustomManifestPreset>(StringComparer.Ordinal);
        foreach (var preset in presets)
        {
            if (preset == null || preset.IsBuiltIn) continue;
            if (!string.Equals(preset.HomeLaunchModeId, HomeLaunchModeIds.SteamCn, StringComparison.Ordinal)) continue;
            if (!SteamAppInfoService.TryNormalizeAppId(preset.AppId, out var appId)) continue;
            targets.TryAdd(appId, preset);
        }
        return targets;
    }

    private static string DisplayName(CustomManifestPreset preset)
    {
        if (!string.IsNullOrWhiteSpace(preset.Name)) return preset.Name.Trim();
        if (!string.IsNullOrWhiteSpace(preset.AppId)) return preset.AppId.Trim();
        return "未命名游戏";
    }

    private static string? ResolveSteamApps(AppSettings settings, List<string> errors)
    {
        var library = settings.SteamLibraryPath?.Trim() ?? "";
        if (library.Length == 0)
        {
            errors.Add("未配置有效的 SteamLibrary 路径，请先在「设置」中填写。");
            return null;
        }
        string steamapps;
        try { steamapps = Path.GetFullPath(Path.Combine(library, "steamapps")); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            errors.Add("SteamLibrary 路径无效：" + ex.Message);
            return null;
        }
        if (!Directory.Exists(steamapps))
        {
            errors.Add($"找不到 SteamLibrary 的 steamapps 目录：{steamapps}");
            return null;
        }
        return steamapps;
    }

    private static string GetKindDirectory(string steamapps, SteamDownloadCacheKind kind) =>
        Path.Combine(steamapps, kind == SteamDownloadCacheKind.Downloading ? "downloading" : "temp");

    private static bool PathsEqual(string left, string right)
    {
        try
        {
            return string.Equals(
                Path.GetFullPath(left).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                Path.GetFullPath(right).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private static bool IsReparsePoint(string path)
    {
        try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private static bool ReadAcfNeedsStateRepair(string steamapps, string appId)
    {
        var acfPath = Path.Combine(steamapps, $"appmanifest_{appId}.acf");
        if (!File.Exists(acfPath)) return false;
        try
        {
            var snapshot = SteamManifestUpdateGuard.ReadSnapshot(File.ReadAllText(acfPath));
            return string.Equals(snapshot.AppId, appId, StringComparison.Ordinal)
                && NeedsAcfDownloadStateRepair(snapshot);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SteamAppInfoException)
        {
            return false;
        }
    }

    private static bool TryMeasureDirectory(string root, out long bytes, out int fileCount,
        out DateTime lastWriteUtc, out string reason)
    {
        bytes = 0;
        fileCount = 0;
        lastWriteUtc = Directory.GetLastWriteTimeUtc(root);
        reason = "";
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            var current = pending.Pop();
            foreach (var entry in new DirectoryInfo(current).EnumerateFileSystemInfos())
            {
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    reason = $"包含重解析点：{entry.FullName}";
                    return false;
                }
                if (entry is DirectoryInfo directory)
                {
                    pending.Push(directory.FullName);
                }
                else if (entry is FileInfo file)
                {
                    bytes += file.Length;
                    fileCount++;
                    if (file.LastWriteTimeUtc > lastWriteUtc) lastWriteUtc = file.LastWriteTimeUtc;
                }
            }
        }
        return true;
    }

    private static long DeleteDirectoryTree(string root)
    {
        // 删除前完整检查重解析点，避免目录联接/符号链接把删除带到其他位置。
        if (!TryMeasureDirectory(root, out _, out _, out _, out var reason))
            throw new IOException(reason);

        long removedBytes = 0;
        DeleteDirectoryRecursive(root, ref removedBytes);
        return removedBytes;
    }

    private static void DeleteDirectoryRecursive(string directory, ref long removedBytes)
    {
        foreach (var entry in new DirectoryInfo(directory).EnumerateFileSystemInfos())
        {
            if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException($"包含重解析点：{entry.FullName}");
            if (entry is DirectoryInfo child)
            {
                DeleteDirectoryRecursive(child.FullName, ref removedBytes);
            }
            else if (entry is FileInfo file)
            {
                var length = file.Length;
                ClearReadOnly(file.FullName);
                file.Delete();
                removedBytes += length;
            }
        }
        ClearReadOnly(directory);
        Directory.Delete(directory, recursive: false);
    }

    private static long DeleteSingleFile(string path)
    {
        var length = new FileInfo(path).Length;
        ClearReadOnly(path);
        File.Delete(path);
        return length;
    }

    private static void ClearReadOnly(string path)
    {
        var attributes = File.GetAttributes(path);
        if ((attributes & FileAttributes.ReadOnly) != 0)
            File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);
    }

    private static ulong ParseSize(string? value) =>
        ulong.TryParse((value ?? "").Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : 0;

    private sealed record VdfToken(string Text, bool Quoted, int Start, int Length);
}