using System.Diagnostics;
using System.Runtime.InteropServices;
using SteamCNGameLauncher.Models;

namespace SteamCNGameLauncher.Services.Update;

/// <summary>
/// 启动随 Inno Setup 安装到应用目录的 Kachina 更新器。
/// 自动发现和手动检查共用同一个 Kachina 窗口；确认、下载、安装进度和启动按钮均在其中显示。
/// </summary>
public sealed class KachinaUpdateService
{
    public const string UpdaterFileName = KachinaSessionPackage.UpdaterFileName;

    public static KachinaUpdateService Instance { get; } = new();

    private KachinaUpdateService()
    {
    }

    public string UpdaterPath => Path.Combine(InstallationPaths.Root, UpdaterFileName);
    private Process? _activeProcess;
    private readonly SemaphoreSlim _launchLock = new(1, 1);

    internal async Task<UpdateLaunchResult> ShowAsync(
        string? sourceId,
        LauncherUpdateInfo? update = null,
        IProgress<UpdatePackageDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var lockTaken = false;
        try
        {
            await _launchLock.WaitAsync(cancellationToken);
            lockTaken = true;
            if (_activeProcess is { HasExited: false })
            {
                _activeProcess.Refresh();
                if (_activeProcess.MainWindowHandle != IntPtr.Zero)
                {
                    ShowWindow(_activeProcess.MainWindowHandle, 9);
                    SetForegroundWindow(_activeProcess.MainWindowHandle);
                }
                return UpdateLaunchResult.Running;
            }
            _activeProcess?.Dispose();
            _activeProcess = null;
            var normalizedSource = UpdateSourcePolicy.Normalize(sourceId);
            var updaterPath = UpdaterPath;
            if (!File.Exists(updaterPath))
            {
                return UpdateLaunchResult.Failed("更新程序不存在，请从发布页重新下载安装。");
            }

            if (normalizedSource == UpdateSourceIds.Cnb && CnbRequestGate.Shared.Notice is { } notice)
                return UpdateLaunchResult.Failed(notice);

            if (update is null)
            {
                try
                {
                    update = await UpdateService.Instance.GetLatestUpdateAsync(normalizedSource,
                        new SettingsService().Load().BetaChannel);
                }
                catch (HttpRequestException ex) when (normalizedSource == UpdateSourceIds.Cnb &&
                    ex.StatusCode == System.Net.HttpStatusCode.TooManyRequests)
                {
                    return UpdateLaunchResult.Failed(ex.Message);
                }
                catch (Exception ex)
                {
                    // 检测服务故障不阻止用户打开更新窗口、切换来源后重试。
                    LogService.Instance.AddLog($"[更新] 暂时无法读取版本说明：{ex.Message}");
                }
            }
            string sessionPath;
            if (normalizedSource == UpdateSourceIds.Cnb)
            {
                if (update is null)
                    return UpdateLaunchResult.Failed("无法确定要下载的 CNB 版本，请重新检查更新。");
                LogService.Instance.AddLog(
                    $"[更新] 检查 CNB 差分包：{update.Version}");
                sessionPath = await KachinaFullPackageDownloader.DownloadAsync(
                    update, progress, cancellationToken,
                    message => LogService.Instance.AddLog($"[更新] {message}")).ConfigureAwait(false);
                LogService.Instance.AddLog(
                    $"[更新] CNB 完整更新包 SHA-256 校验通过：{update.Version}");
            }
            else
            {
                sessionPath = await KachinaSessionPackage.CreateAsync(updaterPath, update)
                    .ConfigureAwait(false);
            }
            cancellationToken.ThrowIfCancellationRequested();
            var startInfo = new ProcessStartInfo
            {
                FileName = sessionPath,
                WorkingDirectory = InstallationPaths.Root,
                UseShellExecute = true
            };
            // 不使用 -I / -S：先由用户在窗口中确认，下载和安装结束后保留“启动”按钮。
            startInfo.ArgumentList.Add("-D");
            startInfo.ArgumentList.Add(InstallationPaths.Root.TrimEnd(Path.DirectorySeparatorChar));
            startInfo.ArgumentList.Add("--source");
            startInfo.ArgumentList.Add(normalizedSource);

            var process = Process.Start(startInfo);
            if (process is null)
            {
                return UpdateLaunchResult.Failed("Windows 未能启动更新程序。");
            }
            _activeProcess = process;
            _ = CleanupSessionAsync(process, sessionPath);

            LogService.Instance.AddLog(
                $"[更新] 已启动 Kachina，来源：{UpdateSourcePolicy.GetDisplayName(normalizedSource)}");
            return UpdateLaunchResult.Running;
        }
        catch (Exception ex)
        {
            if (ex is OperationCanceledException && cancellationToken.IsCancellationRequested)
            {
                LogService.Instance.AddLog("[更新] 已取消更新。");
                return UpdateLaunchResult.Cancelled;
            }
            LogService.Instance.AddLog(
                $"[更新] Kachina 启动失败：{ex.GetType().Name}: {ex.Message}");
            return UpdateLaunchResult.Failed(ex.Message);
        }
        finally
        {
            if (lockTaken) _launchLock.Release();
        }
    }

    private static async Task CleanupSessionAsync(Process process, string path)
    {
        try
        {
            await process.WaitForExitAsync().ConfigureAwait(false);
            File.Delete(path);
            // 仅删除本次创建的空目录；不递归删除，保留更新器写入的日志等诊断文件。
            Directory.Delete(Path.GetDirectoryName(path)!);
        }
        catch { /* 主程序被更新器关闭时，临时副本由系统临时文件清理策略处理。 */ }
    }

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr window, int command);
}
