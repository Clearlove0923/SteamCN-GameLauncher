using System.Globalization;

namespace SteamCNGameLauncher.Services;

internal sealed record SteamDownloadState(IReadOnlyList<string> Reasons, string? Conflict, bool MayResume)
{
    public bool NeedsRepair => Conflict == null && Reasons.Count > 0;

    // 配置检测使用在线版本，离线清理只允许与已保存版本（缺失时用本机版本）一致的目标。
    public static SteamDownloadState ForCleanup(SteamAcfSnapshot snapshot, string? savedBuild)
    {
        if (!TryBuild(snapshot.BuildId, out var installed))
            return new([], "本机 BuildID 无效，请先检测配置。", true);
        if (string.IsNullOrWhiteSpace(savedBuild)) return Analyze(snapshot, installed, "本机版本");
        if (!TryBuild(savedBuild, out var expected) || installed > expected)
            return new([], "预设版本无效或落后，请先检测配置。", true);
        return Analyze(snapshot, expected, "预设版本");
    }

    private static bool TryBuild(string? text, out ulong build) =>
        ulong.TryParse(text?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out build) && build > 0;

    public static SteamDownloadState Analyze(SteamAcfSnapshot snapshot, ulong expectedBuild, string source = "最新信息")
    {
        var reasons = new List<string>();
        var target = snapshot.TargetBuildId.Trim();
        if (target.Length > 0 && target != "0")
        {
            if (!TryBuild(target, out var build))
                return new([], "现有 ACF 的 TargetBuildID 无效，无法安全比较版本。", true);
            if (build != expectedBuild)
                return new([], $"版本信息冲突：Steam 记录的目标 BuildID 为 {build}，{source}为 {expectedBuild}。", true);
            reasons.Add($"TargetBuildID={target}");
        }
        var flags = snapshot.StateFlags.Trim();
        if (flags.Length > 0 && flags != "4") reasons.Add($"StateFlags={flags}");
        var total = ParseNonNegative(snapshot.BytesToDownload);
        var done = ParseNonNegative(snapshot.BytesDownloaded);
        if (total > done) reasons.Add($"待下载 {FormatBytes(total - done)}");
        if (ParseNonNegative(snapshot.StagingSize) > 0) reasons.Add("暂存区未清空");
        if (snapshot.DownloadType.Trim() == "4") reasons.Add("DownloadType=4");
        return new(reasons, null, reasons.Count > 0 || flags.Length == 0);
    }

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