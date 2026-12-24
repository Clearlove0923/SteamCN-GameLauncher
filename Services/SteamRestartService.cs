using System.Diagnostics;

namespace SteamCNGameLauncher.Services;

public enum SteamRestartStatus
{
    Restarted,
    Started,
    SteamExecutableMissing,
    ShutdownFailed,
    ShutdownTimedOut,
    LaunchFailed,
    ConfigurationChanged,
}

public sealed record SteamRestartResult(SteamRestartStatus Status, string Message)
{
    public bool IsSuccess => Status is SteamRestartStatus.Restarted or SteamRestartStatus.Started;
}

/// <summary>
/// 一键重启 Steam：先用 steam.exe -shutdown 请求正在运行的 Steam 优雅退出，等主进程退出后
/// 再启动 steam.exe，让 Steam 重新读取本机 appmanifest_*.acf。不会强制结束 Steam 进程，
/// 避免它在退出时把内存里的旧状态写回覆盖新配置。
/// </summary>
public sealed class SteamRestartService
{
    private static readonly TimeSpan DefaultShutdownTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan DefaultPollInterval = TimeSpan.FromMilliseconds(300);
    private static readonly TimeSpan DefaultSettleDelay = TimeSpan.FromMilliseconds(500);

    private readonly SteamService _steamService;
    private readonly Func<string?, string?> _resolveExecutable;
    private readonly Func<bool> _isSteamRunning;
    private readonly Action<string, string, string?> _startProcess;
    private readonly Func<TimeSpan, TimeSpan, CancellationToken, Task<bool>> _waitForExit;
    private readonly TimeSpan _shutdownTimeout;
    private readonly TimeSpan _pollInterval;
    private readonly TimeSpan _settleDelay;

    public SteamRestartService(SteamService? steamService = null)
    {
        _steamService = steamService ?? new SteamService();
        _resolveExecutable = ResolveSteamExecutableCore;
        _isSteamRunning = IsSteamRunningCore;
        _startProcess = StartProcessCore;
        _waitForExit = WaitForExitCore;
        _shutdownTimeout = DefaultShutdownTimeout;
        _pollInterval = DefaultPollInterval;
        _settleDelay = DefaultSettleDelay;
    }

    internal SteamRestartService(
        TimeSpan shutdownTimeout,
        TimeSpan pollInterval,
        TimeSpan settleDelay,
        Func<bool> isSteamRunning,
        Action<string, string, string?> startProcess,
        Func<TimeSpan, TimeSpan, CancellationToken, Task<bool>> waitForExit,
        string? resolvedExecutable)
    {
        _steamService = new SteamService();
        _resolveExecutable = _ => resolvedExecutable;
        _isSteamRunning = isSteamRunning;
        _startProcess = startProcess;
        _waitForExit = waitForExit;
        _shutdownTimeout = shutdownTimeout;
        _pollInterval = pollInterval;
        _settleDelay = settleDelay;
    }

    internal static string? FindRunningGame(IEnumerable<SteamCNGameLauncher.Models.CustomManifestPreset> presets)
    {
        foreach (var preset in presets)
        {
            string name = Path.GetFileNameWithoutExtension(preset.ClientExePath?.Trim()) ?? "";
            if (string.IsNullOrEmpty(name)) continue;
            var processes = Process.GetProcessesByName(name);
            try
            {
                if (processes.Length > 0) return name;
            }
            finally { foreach (var process in processes) process.Dispose(); }
        }
        return null;
    }

    public string? ResolveSteamExecutable(string? configuredInstallPath) => _resolveExecutable(configuredInstallPath);

    public async Task<SteamRestartResult> RestartAsync(
        string? configuredInstallPath, IProgress<string>? progress = null, CancellationToken cancellationToken = default,
        IReadOnlyDictionary<string, string>? expectedConfigs = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var steamExe = _resolveExecutable(configuredInstallPath);
        if (string.IsNullOrWhiteSpace(steamExe))
            return new(SteamRestartStatus.SteamExecutableMissing,
                "未找到 steam.exe，请先在「设置」中配置正确的 Steam 安装路径。");
        var workingDirectory = Path.GetDirectoryName(steamExe);

        bool wasRunning;
        try { wasRunning = _isSteamRunning(); }
        catch { return new(SteamRestartStatus.ShutdownFailed, "无法确认 Steam 进程状态，请稍后重试。"); }

        if (wasRunning)
        {
            var error = await RequestExitAsync(steamExe, progress, cancellationToken).ConfigureAwait(false);
            if (error != null) return error;
        }

        cancellationToken.ThrowIfCancellationRequested();
        bool changed = false;
        if (expectedConfigs?.Count > 0)
        {
            progress?.Report("正在复查 Steam 配置…");
            foreach (var pair in expectedConfigs)
            {
                try { changed |= await File.ReadAllTextAsync(pair.Key).ConfigureAwait(false) != pair.Value; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { changed = true; }
            }
        }
        progress?.Report("正在启动 Steam…");
        try
        {
            _startProcess(steamExe, "", workingDirectory);
        }
        catch (Exception ex)
        {
            return new(SteamRestartStatus.LaunchFailed, "Steam 已退出，但重新启动失败：" + ex.Message);
        }

        if (changed)
            return new(SteamRestartStatus.ConfigurationChanged,
                "已启动 Steam，但部分 ACF 已变化或无法读取。请重新检测，必要时先退出 Steam 再更新。");
        return wasRunning
            ? new(SteamRestartStatus.Restarted, "Steam 已重新启动，正在重新读取配置文件。")
            : new(SteamRestartStatus.Started, "Steam 未在运行，已直接启动 Steam。");
    }

    private string? ResolveSteamExecutableCore(string? configuredInstallPath)
    {
        if (!string.IsNullOrWhiteSpace(configuredInstallPath))
        {
            var configuredExe = Path.Combine(configuredInstallPath.Trim(), "steam.exe");
            if (File.Exists(configuredExe)) return configuredExe;
        }

        var detectedPath = _steamService.DetectSteamInstallPath();
        if (string.IsNullOrWhiteSpace(detectedPath)) return null;
        var detectedExe = Path.Combine(detectedPath, "steam.exe");
        return File.Exists(detectedExe) ? detectedExe : null;
    }

    public bool IsRunning() => _isSteamRunning();

    // 成功或已退出返回 null。清理流程在用户确认后只退出，不立即重新启动。
    public async Task<SteamRestartResult?> ExitAsync(string? installPath, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!_isSteamRunning()) return null;
        var exe = _resolveExecutable(installPath);
        if (string.IsNullOrWhiteSpace(exe))
            return new(SteamRestartStatus.SteamExecutableMissing, "找不到 steam.exe，请手动退出 Steam。");
        return await RequestExitAsync(exe, null, cancellationToken).ConfigureAwait(false);
    }

    private async Task<SteamRestartResult?> RequestExitAsync(string steamExe, IProgress<string>? progress,
        CancellationToken cancellationToken)
    {
        var workingDirectory = Path.GetDirectoryName(steamExe);
        progress?.Report("正在关闭 Steam…");
        try
        {
            _startProcess(steamExe, "-shutdown", workingDirectory);
        }
        catch (Exception ex)
        {
            return new(SteamRestartStatus.ShutdownFailed, "无法请求 Steam 退出：" + ex.Message);
        }

        bool exited;
        try
        {
            exited = await _waitForExit(_shutdownTimeout, _pollInterval, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }

        if (!exited)
            return new(SteamRestartStatus.ShutdownTimedOut,
                $"Steam 未在 {Math.Max(1, (int)_shutdownTimeout.TotalSeconds)} 秒内完全退出，请手动从托盘退出 Steam 后再试。本次没有强制结束 Steam 进程。");

        if (_settleDelay > TimeSpan.Zero)
            await Task.Delay(_settleDelay, cancellationToken).ConfigureAwait(false);
        return null;
    }

    internal static bool IsSteamRunningCore()
    {
        var processes = Process.GetProcessesByName("steam");
        try { return processes.Length > 0; }
        finally { foreach (var process in processes) process.Dispose(); }
    }

    private static void StartProcessCore(string fileName, string arguments, string? workingDirectory)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = fileName,
            Arguments = arguments,
            UseShellExecute = true,
        };
        if (!string.IsNullOrWhiteSpace(workingDirectory))
            startInfo.WorkingDirectory = workingDirectory;
        Process.Start(startInfo);
    }

    private static async Task<bool> WaitForExitCore(
        TimeSpan timeout, TimeSpan pollInterval, CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!IsSteamRunningCore()) return true;
            if (DateTime.UtcNow >= deadline) return false;
            await Task.Delay(pollInterval, cancellationToken).ConfigureAwait(false);
        }
    }
}