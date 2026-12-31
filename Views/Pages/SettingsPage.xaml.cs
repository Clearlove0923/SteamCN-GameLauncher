using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage.Pickers;
using SteamCNGameLauncher.Models;
using SteamCNGameLauncher.Services;
using SteamCNGameLauncher.Services.Home;
using SteamCNGameLauncher.Services.Update;

namespace SteamCNGameLauncher.Views.Pages;

public sealed partial class SettingsPage : Page
{
    private readonly SettingsService _settingsService = new();
    private readonly SteamService _steamService = new();
    private readonly SteamAccountService _steamAccountService = new();
    private readonly LogService _logService = LogService.Instance;
    private AppSettings _settings = new();
    private CancellationTokenSource? _ffmpegCheck;
    private bool _offerFFmpegInstall;

    // 防止 UI 初始化时触发 Toggled / LostFocus 事件
    private bool _isLoading = true;

    public SettingsPage()
    {
        InitializeComponent();
        AdaptiveForm.StackWhenNarrow(CacheOptions, 480);
        AdaptiveForm.StackWhenNarrow(updateUiPreviewPanel, 470);
        AdaptiveForm.StackWhenNarrow(FFmpegVersionPanel, 420);
        AdaptiveForm.StackWhenNarrow(FFmpegAutoPanel, 420);
        CacheLimits.SizeChanged += (_, e) =>
            CacheLimits.Orientation = e.NewSize.Width < 360 ? Orientation.Vertical : Orientation.Horizontal;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _isLoading = true;

        // 从 AppInfo 填充版本信息
        txtAppName.Text = AppInfo.AppName;
        txtAppVersion.Text = $"版本 {AppInfo.FullVersion}";
        txtCopyright.Text = AppInfo.Copyright;

#if DEBUG
        updateUiPreviewSeparator.Visibility = Visibility.Visible;
        updateUiPreviewPanel.Visibility = Visibility.Visible;
#endif

        _settings = _settingsService.Load();

        // 加载 Steam 全局配置（v2.2.0 起在此页面统一管理）
        txtSteamPath.Text = _settings.SteamInstallPath;
        txtLibraryPath.Text = _settings.SteamLibraryPath;
        txtSteamId.Text = _settings.SteamId;

        // 若 Steam 路径与库路径为空，尝试自动检测填入
        AutoDetectGlobalPaths();
        if (string.IsNullOrWhiteSpace(txtSteamId.Text)) DetectSteamAccounts(showError: false);

        tglDeveloperMode.IsOn = _settings.DeveloperMode;
        tglDebugMode.IsOn = _settings.DebugMode;
        tglBetaChannel.IsOn = _settings.BetaChannel;
        tglFFmpegAuto.IsOn = _settings.AutoUpdateFFmpeg;
        tglGameUpdates.IsOn = _settings.GameUpdatesEnabled;
        SetUpdateSourceSelection(_settings.UpdateSourceId);
        numHomeCacheMegabytes.Value = Math.Clamp(_settings.HomeCacheMaximumMegabytes, 128, 4096);
        numHomeCacheRetentionDays.Value = Math.Clamp(_settings.HomeCacheRetentionDays, 1, 90);

        // 设置语言选项（当前预留，ComboBox 禁用）
        SetLanguageSelection(_settings.Language);

        // 开发者模式相关 UI 状态
        UpdateDeveloperPanel();

        // 填充设置文件路径
        var settingsPath = System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "SteamCN-GameLauncher",
            "settings.json");
        runSettingsPath.Text = settingsPath;

        // 订阅更新通知事件，并回放已缓存的结果（防止检查早于页面加载完成）
        UpdateService.Instance.UpdateAvailable += OnUpdateAvailable;
        UpdateService.Instance.ReplayIfPending();

        _isLoading = false;
        _ = RefreshHomeCacheSizeAsync();
        _ = RefreshFFmpegAsync(force: false);
    }

    private async Task RefreshHomeCacheSizeAsync()
    {
        try
        {
            var bytes = await HomeContentServiceFactory.Instance.GetCacheSizeAsync();
            if (!IsLoaded) return;
            txtHomeCacheStatus.Text = bytes == 0
                ? "当前没有首页缓存。打开受支持游戏的首页后会按需获取内容。"
                : $"当前占用 {FormatBytes(bytes)}；容量上限 {_settings.HomeCacheMaximumMegabytes} MB，最长保留 {_settings.HomeCacheRetentionDays} 天。";
        }
        catch (Exception ex)
        {
            _logService.AddLog($"[首页缓存] 无法读取缓存大小：{ex.GetType().Name}: {ex.Message}");
            if (IsLoaded) txtHomeCacheStatus.Text = "无法读取缓存大小，请稍后重试或检查缓存目录权限。";
        }
    }

    private async void ClearHomeCache_Click(object sender, RoutedEventArgs e)
    {
        btnClearHomeCache.IsEnabled = false;
        txtHomeCacheStatus.Text = "正在清理…";
        try
        {
            await HomeContentServiceFactory.Instance.ClearCacheAsync();
            txtHomeCacheStatus.Text = "缓存已清理；再次打开首页时会重新获取内容。";
        }
        catch (Exception ex)
        {
            _logService.AddLog($"[首页缓存] 清理失败：{ex.GetType().Name}: {ex.Message}");
            txtHomeCacheStatus.Text = "缓存清理失败，请稍后重试或检查缓存目录权限。";
        }
        finally
        {
            btnClearHomeCache.IsEnabled = true;
        }
    }

    private void HomeCachePolicy_ValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (_isLoading || double.IsNaN(sender.Value)) return;
        _settings.HomeCacheMaximumMegabytes = (int)Math.Clamp(numHomeCacheMegabytes.Value, 128, 4096);
        _settings.HomeCacheRetentionDays = (int)Math.Clamp(numHomeCacheRetentionDays.Value, 1, 90);
        SaveSettings();
        _ = RefreshHomeCacheSizeAsync();
    }

    private static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB"];
        var value = (double)Math.Max(0, bytes);
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        return $"{value:0.##} {units[unit]}";
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        // 取消订阅，防止内存泄漏
        UpdateService.Instance.UpdateAvailable -= OnUpdateAvailable;
        _ffmpegCheck?.Cancel();
        _ffmpegCheck = null;
    }

    // ── Steam 全局配置：自动检测 ──────────────────────────────────────────────

    private void AutoDetectGlobalPaths()
    {
        var changed = false;

        if (string.IsNullOrWhiteSpace(txtSteamPath.Text))
        {
            var steamPath = _steamService.DetectSteamInstallPath();
            if (!string.IsNullOrEmpty(steamPath))
            {
                txtSteamPath.Text = steamPath;
                _settings.SteamInstallPath = steamPath;
                _logService.AddLog($"已自动识别 Steam 安装路径：{steamPath}");
                changed = true;
            }
        }

        if (string.IsNullOrWhiteSpace(txtLibraryPath.Text))
        {
            var libraries = _steamService.DetectSteamLibraryPaths();
            if (libraries.Count > 0)
            {
                txtLibraryPath.Text = libraries[0];
                _settings.SteamLibraryPath = libraries[0];
                _logService.AddLog($"已自动识别 SteamLibrary 路径：{libraries[0]}");
                changed = true;
            }
        }

        if (changed) SaveSettings();
    }

    // ── Steam 全局配置：手动编辑 ──────────────────────────────────────────────

    private void SteamPath_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_isLoading) return;
        var value = txtSteamPath.Text.Trim();
        if (value == _settings.SteamInstallPath) return;
        _settings.SteamInstallPath = value;
        SaveSettings();
        if (string.IsNullOrWhiteSpace(txtSteamId.Text)) DetectSteamAccounts(showError: false);
    }

    private void LibraryPath_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_isLoading) return;
        var value = txtLibraryPath.Text.Trim();
        if (value == _settings.SteamLibraryPath) return;
        _settings.SteamLibraryPath = value;
        SaveSettings();
    }

    private void SteamId_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_isLoading) return;
        var value = txtSteamId.Text.Trim();
        if (value == _settings.SteamId) return;
        _settings.SteamId = value;
        cmbSteamAccounts.ItemsSource = null;
        cmbSteamAccounts.Visibility = Visibility.Collapsed;
        txtSteamIdStatus.Text = string.IsNullOrWhiteSpace(value)
            ? "SteamID 已清空，可使用“自动检测”重新读取本地账号。"
            : "已保存手动填写的 SteamID64。";
        SaveSettings();
    }

    private void DetectSteamId_Click(object sender, RoutedEventArgs e)
        => DetectSteamAccounts(showError: true);

    private void DetectSteamAccounts(bool showError)
    {
        cmbSteamAccounts.ItemsSource = null;
        cmbSteamAccounts.SelectedItem = null;
        cmbSteamAccounts.Visibility = Visibility.Collapsed;

        var result = _steamAccountService.Discover(txtSteamPath.Text);
        if (!result.IsSuccess)
        {
            txtSteamIdStatus.Text = result.Error;
            if (showError) _logService.AddLog($"SteamID 自动检测失败：{result.Error}");
            return;
        }

        if (result.Accounts.Count == 1)
        {
            ApplySteamAccount(result.Accounts[0]);
            txtSteamIdStatus.Text = $"已从 Steam 本地配置识别账号：{result.Accounts[0].DisplayText}";
            return;
        }

        cmbSteamAccounts.ItemsSource = result.Accounts;
        cmbSteamAccounts.Visibility = Visibility.Visible;
        txtSteamIdStatus.Text = $"检测到 {result.Accounts.Count} 个账号；最近登录账号排在首位，请确认要使用的账号。";

        var current = result.Accounts.FirstOrDefault(account => account.SteamId == txtSteamId.Text.Trim());
        if (current != null) cmbSteamAccounts.SelectedItem = current;
    }

    private void SteamAccount_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isLoading || cmbSteamAccounts.SelectedItem is not SteamAccountInfo account) return;
        ApplySteamAccount(account);
        txtSteamIdStatus.Text = $"已选择 Steam 账号：{account.DisplayText}";
    }

    private void ApplySteamAccount(SteamAccountInfo account)
    {
        txtSteamId.Text = account.SteamId;
        if (_settings.SteamId == account.SteamId) return;
        _settings.SteamId = account.SteamId;
        SaveSettings();
        _logService.AddLog($"已从 Steam 本地配置获取 SteamID64：{account.SteamId}");
    }

    private void DetectSteamPath_Click(object sender, RoutedEventArgs e)
    {
        var steamPath = _steamService.DetectSteamInstallPath();
        if (steamPath != null)
        {
            txtSteamPath.Text = steamPath;
            _settings.SteamInstallPath = steamPath;
            SaveSettings();
            _logService.AddLog($"已自动识别 Steam 安装路径：{steamPath}");
            if (string.IsNullOrWhiteSpace(txtSteamId.Text)) DetectSteamAccounts(showError: false);
        }
        else
        {
            _logService.AddLog("未检测到 Steam 安装路径，请手动选择");
        }
    }

    private async void BrowseSteamPath_Click(object sender, RoutedEventArgs e)
    {
        var picker = new FolderPicker();
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow);
        WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);
        picker.FileTypeFilter.Add("*");

        var folder = await picker.PickSingleFolderAsync();
        if (folder == null) return;

        // 验证选择的文件夹中是否有 steam.exe
        var steamExe = System.IO.Path.Combine(folder.Path, "steam.exe");
        if (!System.IO.File.Exists(steamExe))
        {
            var dialog = new ContentDialog
            {
                Title = "提示",
                Content = $"所选文件夹中未找到 steam.exe，是否仍然使用该路径？\n{folder.Path}",
                PrimaryButtonText = "使用",
                CloseButtonText = "取消",
                XamlRoot = XamlRoot
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        }

        txtSteamPath.Text = folder.Path;
        _settings.SteamInstallPath = folder.Path;
        SaveSettings();
        _logService.AddLog($"已手动选择 Steam 安装路径：{folder.Path}");
        if (string.IsNullOrWhiteSpace(txtSteamId.Text)) DetectSteamAccounts(showError: false);
    }

    private async void DetectLibraryPath_Click(object sender, RoutedEventArgs e)
    {
        var libraries = _steamService.DetectSteamLibraryPaths();
        if (libraries.Count == 0)
        {
            _logService.AddLog("未检测到 Steam 游戏库路径，请手动选择");
            await ShowInfoAsync("未检测到 Steam 游戏库路径，请手动选择。");
            return;
        }

        if (libraries.Count == 1)
        {
            txtLibraryPath.Text = libraries[0];
            _settings.SteamLibraryPath = libraries[0];
            SaveSettings();
            _logService.AddLog($"已自动识别 SteamLibrary 路径：{libraries[0]}");
            return;
        }

        var comboBox = new ComboBox
        {
            ItemsSource = libraries,
            SelectedIndex = 0,
            Width = Math.Clamp(XamlRoot.Size.Width - 96, 1, 520)
        };

        var dialog = new ContentDialog
        {
            Title = "检测到多个 Steam 游戏库",
            Content = comboBox,
            PrimaryButtonText = "确定",
            CloseButtonText = "取消",
            XamlRoot = XamlRoot
        };

        var result = await dialog.ShowAsync();
        if (result == ContentDialogResult.Primary && comboBox.SelectedItem is string selectedPath)
        {
            txtLibraryPath.Text = selectedPath;
            _settings.SteamLibraryPath = selectedPath;
            SaveSettings();
            _logService.AddLog($"已选择 SteamLibrary 路径：{selectedPath}");
        }
    }

    private async void BrowseLibraryPath_Click(object sender, RoutedEventArgs e)
    {
        var picker = new FolderPicker();
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow);
        WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);
        picker.FileTypeFilter.Add("*");

        var folder = await picker.PickSingleFolderAsync();
        if (folder == null) return;

        var steamappsPath = System.IO.Path.Combine(folder.Path, "steamapps");
        if (!System.IO.Directory.Exists(steamappsPath))
        {
            var dialog = new ContentDialog
            {
                Title = "提示",
                Content = $"所选文件夹中未找到 steamapps 目录，是否仍然使用该路径？\n{folder.Path}",
                PrimaryButtonText = "使用",
                CloseButtonText = "取消",
                XamlRoot = XamlRoot
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        }

        txtLibraryPath.Text = folder.Path;
        _settings.SteamLibraryPath = folder.Path;
        SaveSettings();
        _logService.AddLog($"已手动选择 SteamLibrary 路径：{folder.Path}");
    }

    // ── 更新通知处理 ──────────────────────────────────────────────────────────

    private void OnUpdateAvailable(LauncherUpdateInfo update)
    {
        // 必须回到 UI 线程更新界面
        DispatcherQueue.TryEnqueue(() =>
        {
            txtUpdateMessage.Text = $"版本 {update.Version}\n\n{update.ReleaseNotes}";
            updateCard.Visibility = Visibility.Visible;
        });
    }

    // ── 手动检查更新 ──────────────────────────────────────────────────────────

    private async void BtnCheckUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || !button.IsEnabled) return;
        button.IsEnabled = false;
        txtCheckUpdateStatus.Text = "正在检查更新……";
        var sourceId = GetSelectedUpdateSource();
        try
        {
            var update = await UpdateService.Instance.GetLatestUpdateAsync(sourceId, _settings.BetaChannel);
            if (!ReleaseVersionComparer.IsNewer(update.Version, AppInfo.FullVersion, update.IsPrerelease))
            {
                txtCheckUpdateStatus.Text = "未发现新版本";
                return;
            }
            txtCheckUpdateStatus.Text = $"发现新版本 {update.Version}";
            var prompt = UpdateDialogVisuals.CreateReleaseDialog(XamlRoot, update.Version, update.ReleaseNotes);
            if (await prompt.ShowAsync() == ContentDialogResult.Primary)
                await StartUpdaterOrOfferManualDownloadAsync(sourceId, update);
        }
        catch (Exception ex)
        {
            txtCheckUpdateStatus.Text = $"无法连接 {UpdateSourcePolicy.GetDisplayName(sourceId)}，请稍后重试或切换更新源。";
            _logService.AddLog($"[更新] 手动检查失败：{ex.GetType().Name}: {ex.Message}");
        }
        finally { button.IsEnabled = true; }
    }

    private async void PreviewUpdatePrompt_Click(object sender, RoutedEventArgs e)
    {
#if DEBUG
        var dialog = UpdateDialogVisuals.CreateReleaseDialog(
            XamlRoot,
            "v3.2.0-preview",
            "### 更新功能\n\n" +
            "- 更新弹出提示采用人物装饰双栏布局\n" +
            "- 下载进度界面同步使用人物装饰\n" +
            "- 长版本说明可在右侧独立滚动\n\n" +
            "### 修复问题\n\n" +
            "- 优化不同显示缩放比例下的内容间距\n" +
            "- 保留取消下载与稍后更新操作");
        await dialog.ShowAsync();
#else
        await Task.CompletedTask;
#endif
    }

    private async void PreviewUpdateProgress_Click(object sender, RoutedEventArgs e)
    {
#if DEBUG
        var visuals = UpdateDialogVisuals.CreateDownloadProgressDialog(XamlRoot);
        using var cancellation = new CancellationTokenSource();
        var simulation = SimulateUpdateProgressAsync(
            visuals.Status, visuals.ProgressBar, cancellation.Token);
        await visuals.Dialog.ShowAsync();
        cancellation.Cancel();
        try { await simulation; }
        catch (OperationCanceledException) { }
#else
        await Task.CompletedTask;
#endif
    }

#if DEBUG
    private static async Task SimulateUpdateProgressAsync(
        TextBlock status,
        ProgressBar progressBar,
        CancellationToken cancellationToken)
    {
        const double totalMegabytes = 175.9;
        progressBar.IsIndeterminate = false;
        for (var percent = 0; percent <= 100; percent++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var receivedMegabytes = totalMegabytes * percent / 100d;
            progressBar.Value = percent;
            status.Text = $"正在从 CNB 顺序下载完整更新包：{receivedMegabytes:F1} / {totalMegabytes:F1} MB（{percent}%）";
            await Task.Delay(70, cancellationToken);
        }
        status.Text = "模拟下载完成；关闭此窗口即可返回设置页。";
    }
#endif

    private async Task OpenManualUpdatePageAsync(string sourceId)
    {
        try
        {
            await Windows.System.Launcher.LaunchUriAsync(
                new Uri(UpdateSourcePolicy.GetManualDownloadUrl(sourceId)));
        }
        catch (Exception ex)
        {
            txtCheckUpdateStatus.Text = "无法打开发布页，请稍后重试。";
            _logService.AddLog($"[更新] 无法打开 {UpdateSourcePolicy.GetDisplayName(sourceId)} 发布页：{ex.Message}");
        }
    }

    // ── 立即下载 ──────────────────────────────────────────────────────────────

    private async void BtnDownload_Click(object sender, RoutedEventArgs e)
    {
        await StartUpdaterOrOfferManualDownloadAsync(GetSelectedUpdateSource());
    }

    private async Task StartUpdaterOrOfferManualDownloadAsync(string sourceId, LauncherUpdateInfo? update = null)
    {
        var error = await KachinaUpdateUi.ShowAsync(XamlRoot, sourceId, update);
        if (error is null) return;

        _logService.AddLog($"[更新] 将回退到手动下载：{error}");
        var manualUrl = UpdateSourcePolicy.GetManualDownloadUrl(sourceId);
        var dialog = new ContentDialog
        {
            Title = "无法启动自动更新",
            Content = $"{error}\n\n可以改用浏览器打开 {UpdateSourcePolicy.GetDisplayName(sourceId)} 发布页手动下载。",
            PrimaryButtonText = "打开下载页",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot
        };
        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
        {
            try
            {
                await Windows.System.Launcher.LaunchUriAsync(new Uri(manualUrl));
            }
            catch (Exception ex)
            {
                _logService.AddLog($"[更新] 无法打开手动下载页面：{ex.Message}");
            }
        }
    }

    private string GetSelectedUpdateSource()
    {
        if (cmbUpdateSource.SelectedItem is ComboBoxItem item && item.Tag is string tag)
            return UpdateSourcePolicy.Normalize(tag);
        return UpdateSourcePolicy.Normalize(_settings.UpdateSourceId);
    }

    private void UpdateSource_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isLoading || cmbUpdateSource.SelectedItem is not ComboBoxItem item || item.Tag is not string tag) return;
        SetUpdateSourceSelection(tag);
        _settings.UpdateSourceId = UpdateSourcePolicy.Normalize(tag);
        SaveSettings();
    }

    private void PreferredUpdateSource_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isLoading || cmbPreferredUpdateSource.SelectedItem is not ComboBoxItem item || item.Tag is not string tag) return;
        SetUpdateSourceSelection(tag);
        _settings.UpdateSourceId = UpdateSourcePolicy.Normalize(tag);
        SaveSettings();
    }

    // ── 开发者模式 ────────────────────────────────────────────────────────────

    private void DeveloperMode_Toggled(object sender, RoutedEventArgs e)
    {
        if (_isLoading) return;

        _settings.DeveloperMode = tglDeveloperMode.IsOn;
        UpdateDeveloperPanel();
        SaveSettings();
    }

    private void DebugMode_Toggled(object sender, RoutedEventArgs e)
    {
        if (_isLoading) return;

        _settings.DebugMode = tglDebugMode.IsOn;
        SaveSettings();
    }

    private async void GameUpdates_Toggled(object sender, RoutedEventArgs e)
    {
        if (_isLoading || tglGameUpdates.IsOn == _settings.GameUpdatesEnabled) return;
        bool enabled = tglGameUpdates.IsOn;
        if (_settingsService.Update(settings => settings.GameUpdatesEnabled = enabled))
        {
            _settings.GameUpdatesEnabled = enabled;
            return;
        }
        tglGameUpdates.IsOn = _settings.GameUpdatesEnabled;
        await ShowInfoAsync("无法保存游戏更新设置，已恢复原先的开关状态。");
    }

    private void BetaChannel_Toggled(object sender, RoutedEventArgs e)
    {
        if (_isLoading) return;

        _settings.BetaChannel = tglBetaChannel.IsOn;
        SaveSettings();
    }

    private async void FFmpegAuto_Toggled(object sender, RoutedEventArgs e)
    {
        var enabled = tglFFmpegAuto.IsOn;
        if (_isLoading || enabled == _settings.AutoUpdateFFmpeg) return;
        if (!_settingsService.Update(settings => settings.AutoUpdateFFmpeg = enabled))
        {
            tglFFmpegAuto.IsOn = _settings.AutoUpdateFFmpeg;
            await ShowInfoAsync("自动更新 FFmpeg 的设置保存失败。");
            return;
        }
        _settings.AutoUpdateFFmpeg = enabled;
        ((App)Application.Current).SetFFmpegUpdates(enabled);
        await RefreshFFmpegAsync(force: enabled);
    }

    private async void FFmpegCheck_Click(object sender, RoutedEventArgs e) =>
        await RefreshFFmpegAsync(force: true, manualInstall: _offerFFmpegInstall);

    private async Task RefreshFFmpegAsync(bool force, bool manualInstall = false)
    {
        _ffmpegCheck?.Cancel();
        using var current = new CancellationTokenSource();
        _ffmpegCheck = current;
        _offerFFmpegInstall = false;
        btnFFmpegCheck.IsEnabled = false;
        btnFFmpegCheck.Content = "检查中…";
        txtFFmpegStatus.Text = "正在检查 Windows Essentials 稳定版…";
        var progress = new Progress<string>(text =>
        {
            if (_ffmpegCheck != current) return;
            if (text.StartsWith("正在下载", StringComparison.Ordinal))
            {
                txtFFmpegStatus.Text = text;
                btnFFmpegCheck.Content = "更新中…";
            }
            else txtFFmpegVersion.Text = text;
        });
        try
        {
            var result = await FFmpegUpdateService.Instance.CheckAsync(force,
                manualInstall || _settings.AutoUpdateFFmpeg, current.Token, progress);
            if (_ffmpegCheck != current) return;
            _offerFFmpegInstall = result.CanInstall;
            var local = result.Installed ?? "未安装";
            txtFFmpegVersion.Text = $"本机版本 {local}　稳定版 {result.Latest}";
            var status = result.CanInstall ? "有可用更新" :
                FFmpegUpdateService.IsNewer(local, result.Latest) ? "本机版本较新" : "已是最新版本";
            txtFFmpegStatus.Text = $"{status} · 上次检查 {result.CheckedAt.ToLocalTime():yyyy-MM-dd HH:mm}";
        }
        catch (OperationCanceledException) when (current.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (_ffmpegCheck != current) return;
            txtFFmpegStatus.Text = ex switch
            {
                InvalidDataException => ex.Message,
                UnauthorizedAccessException => "没有写入权限，请检查启动器目录权限。",
                IOException => "文件读写失败，请在转码结束后重试。",
                OperationCanceledException => "检查或下载超时，请稍后重试。",
                _ => "无法检查或更新 FFmpeg，请稍后重试。"
            };
            _logService.AddLog($"[FFmpeg] {ex.Message}");
        }
        finally
        {
            if (_ffmpegCheck == current)
            {
                _ffmpegCheck = null;
                btnFFmpegCheck.Content = _offerFFmpegInstall ? "立即更新" : "检查更新";
                btnFFmpegCheck.IsEnabled = true;
            }
        }
    }

    private void Language_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isLoading) return;
        if (cmbLanguage.SelectedItem is ComboBoxItem item && item.Tag is string tag)
        {
            _settings.Language = tag;
            SaveSettings();
        }
    }

    private async void OpenSettingsDir_Click(object sender, RoutedEventArgs e)
    {
        var settingsDir = System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "SteamCN-GameLauncher");

        try
        {
            if (!System.IO.Directory.Exists(settingsDir))
                System.IO.Directory.CreateDirectory(settingsDir);

            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = settingsDir,
                UseShellExecute = true
            };
            System.Diagnostics.Process.Start(psi);
        }
        catch (Exception ex)
        {
            var dialog = new ContentDialog
            {
                Title = "错误",
                Content = $"无法打开目录：{ex.Message}",
                CloseButtonText = "确定",
                XamlRoot = XamlRoot
            };
            await dialog.ShowAsync();
        }
    }

    private void UpdateDeveloperPanel()
    {
        developerOptionsPanel.Visibility = tglDeveloperMode.IsOn
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void SetLanguageSelection(string language)
    {
        foreach (var item in cmbLanguage.Items.OfType<ComboBoxItem>())
        {
            if (item.Tag is string tag && tag == language)
            {
                cmbLanguage.SelectedItem = item;
                return;
            }
        }
        // 默认选中简体中文
        if (cmbLanguage.Items.Count > 0)
            cmbLanguage.SelectedIndex = 0;
    }

    private void SetUpdateSourceSelection(string? sourceId)
    {
        var normalized = UpdateSourcePolicy.Normalize(sourceId);
        SelectComboTag(cmbUpdateSource, normalized);
        SelectComboTag(cmbPreferredUpdateSource, normalized);
    }

    private static void SelectComboTag(ComboBox comboBox, string tag)
    {
        foreach (var item in comboBox.Items.OfType<ComboBoxItem>())
        {
            if (item.Tag is string itemTag && string.Equals(itemTag, tag, StringComparison.OrdinalIgnoreCase))
            {
                comboBox.SelectedItem = item;
                return;
            }
        }
    }

    private void SaveSettings()
    {
        // 设置页只写入自己管理的全局字段，避免用过期快照覆盖动态自定义配置。
        _settingsService.Update(settings =>
        {
            settings.SteamInstallPath = _settings.SteamInstallPath;
            settings.SteamLibraryPath = _settings.SteamLibraryPath;
            settings.SteamId = _settings.SteamId;
            settings.DeveloperMode = _settings.DeveloperMode;
            settings.DebugMode = _settings.DebugMode;
            settings.BetaChannel = _settings.BetaChannel;
            settings.UpdateSourceId = UpdateSourcePolicy.Normalize(_settings.UpdateSourceId);
            settings.Language = _settings.Language;
            settings.HomeCacheMaximumMegabytes = _settings.HomeCacheMaximumMegabytes;
            settings.HomeCacheRetentionDays = _settings.HomeCacheRetentionDays;
        });
    }

    private async Task ShowInfoAsync(string message)
    {
        var dialog = new ContentDialog
        {
            Title = "提示",
            Content = message,
            CloseButtonText = "确定",
            XamlRoot = XamlRoot
        };
        await dialog.ShowAsync();
    }
}
