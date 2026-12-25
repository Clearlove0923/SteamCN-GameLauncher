namespace SteamCNGameLauncher.Services;

/// <summary>只读的 ACF 版本证据快照，仅用于配置更新检测，不参与写入校验。</summary>
public sealed record SteamAcfSnapshot(
    string AppId,
    string BuildId,
    string TargetBuildId,
    string StateFlags,
    IReadOnlyDictionary<string, string> InstalledDepots,
    string BytesToDownload,
    string BytesDownloaded,
    string StagingSize,
    string DownloadType);