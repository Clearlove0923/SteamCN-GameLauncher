using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using SteamCNGameLauncher.Models;
using SteamCNGameLauncher.Models.Home;
using SteamCNGameLauncher.Services;
using SteamCNGameLauncher.Services.Home;
using SteamCNGameLauncher.Services.Windowing;
using Microsoft.UI.Xaml;

namespace SteamCNGameLauncher.Views.Pages;

public sealed partial class LauncherHomePage : Page
{
    private readonly HomeLayoutProfileCatalog _layoutProfiles = new();
    private readonly SettingsService _settingsService = new();
    private readonly SteamLaunchService _steamLaunchService = new();
    private readonly DirectGameLaunchService _directGameLaunchService = new();
    private readonly AppearanceService _appearanceService = AppearanceService.Instance;
    private readonly LogService _logService = LogService.Instance;
    private readonly HomeBackdropCoordinator _homeBackdrop = HomeBackdropCoordinator.Instance;
    private readonly HomeVideoVariantSelector _videoVariantSelector = HomeContentServiceFactory.VideoSelector;
    private readonly Guid _homeBackdropOwner = Guid.NewGuid();
    private IHomeContentService _homeContentService;
    private string? _activeLayoutProfileId;
    private CancellationTokenSource? _homeContentCancellation;
    private Models.CustomManifestPreset? _currentGame;
    private HomeContent? _currentHomeContent;
    private bool _forceBlackBackground;
    private HomeContentRequest? _activeHomeRequest;
    private SupportedGameRegistry.Match? _activeHomeMatch;
    private bool _navigatedAway;
    private readonly Microsoft.UI.Xaml.DispatcherTimer _playTimeTimer = new() { Interval = TimeSpan.FromSeconds(10) };

    public LauncherHomePage()
    {
        InitializeComponent();
        _playTimeTimer.Tick += (_, _) => UpdatePlayTime();
        Loaded += LauncherHomePage_Loaded;
        Unloaded += LauncherHomePage_Unloaded;
        // 仅调整布局，不重新请求首页或切换媒体。
        SizeChanged += (_, _) => ApplyLayoutProfile(_activeLayoutProfileId);

        _homeContentService = new PreviewHomeContentService();
    }

    private void LauncherHomePage_Loaded(object sender, Microsoft.UI.Xaml.RoutedEventArgs e)
    {
        if (_navigatedAway) return;
        _appearanceService.Changed -= ApplyHomeAppearance;
        _appearanceService.Changed += ApplyHomeAppearance;
        if (_homeContentService is IHomeContentRefreshSource refreshSource)
        {
            // 磁盘旧缓存可以立即显示；后台下载完成后由同一服务推送最新数据。
            refreshSource.ContentRefreshed -= HomeContentService_ContentRefreshed;
            refreshSource.ContentRefreshed += HomeContentService_ContentRefreshed;
        }
        ApplyLayoutProfile(_activeLayoutProfileId);
        ApplyHomeAppearance();
        _playTimeTimer.Start();
        App.MainWindow.Activated -= ResourceWindowActivated;
        App.MainWindow.Activated += ResourceWindowActivated;
        RefreshResources();
        UpdatePlayTime();
    }

    private void LauncherHomePage_Unloaded(object sender, Microsoft.UI.Xaml.RoutedEventArgs e)
    {
        App.MainWindow.Activated -= ResourceWindowActivated;
        _resourceCancellation?.Cancel();
        _playTimeTimer.Stop();
        _appearanceService.Changed -= ApplyHomeAppearance;
        if (_homeContentService is IHomeContentRefreshSource refreshSource)
            refreshSource.ContentRefreshed -= HomeContentService_ContentRefreshed;
        _homeBackdrop.Clear(_homeBackdropOwner);
    }

    private void ApplyHomeAppearance()
    {
        // 页面只控制内容与播放意图，真正的视频播放器始终归窗口底层所有。
        if (_navigatedAway) return;
        var profile = _appearanceService.Settings.GetEffective(AppearancePageIds.Home);
        SetNewsAvailable(profile.ShowHomeNews && _activeHomeMatch is not null);
        ShowHomeAnimationItem.IsChecked = profile.ShowHomeAnimation;
        ShowHomeNewsItem.IsChecked = profile.ShowHomeNews;
        _homeBackdrop.Show(_homeBackdropOwner, _currentHomeContent?.Background,
            profile.ShowHomeAnimation, _forceBlackBackground);
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        _navigatedAway = false;
        var id = e.Parameter as string ?? CustomManifestService.Instance.GetInitialSidebarId();
        if (!string.IsNullOrWhiteSpace(id) && CustomManifestService.Instance.GetById(id) is { } game)
            _ = ShowGameAsync(game);
        else
        {
            _currentGame = null;
            ResetResources();
            _activeHomeRequest = null;
            _activeHomeMatch = null;
            StartGameButton.IsEnabled = false;
            PlayTimeButton.IsEnabled = false;
            // 还没选游戏时隐藏轮播 + 资讯 UI：
            //  - 避免显示空 "资讯" tab 干扰首次启动用户；
            //  - 避免 HomeContentPanel 残留上一次的游戏数据；
            //  - 切换到真游戏后由 ApplyHomeAppearance 按外观档案恢复可见性。
            _currentHomeContent = null;
            _forceBlackBackground = true;
            HomeContentPanel.SetContent(null);
            SetNewsAvailable(false);
            ApplyHomeAppearance();
        }
    }

    public void SwitchGame(string id)
    {
        // 复用现有首页实例，避免 Frame 导航卸载背景时出现短暂黑屏。
        if (CustomManifestService.Instance.GetById(id) is { } game)
            _ = ShowGameAsync(game);
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        _playTimeTimer.Stop();
        _navigatedAway = true;
        _gameUpdatesEnabled = false;
        ResetResources();
        _activeHomeRequest = null;
        _homeContentCancellation?.Cancel();
        _homeBackdrop.Clear(_homeBackdropOwner);
        base.OnNavigatedFrom(e);
    }

    private async Task ShowGameAsync(Models.CustomManifestPreset game)
    {
        // 获取新游戏内容可能需要网络：先冻结旧视频当前帧，待新背景确实可显示再切换。
        _homeBackdrop.Hold(_homeBackdropOwner);
        _currentGame = game;
        ResetResources();
        PlayTimeButton.IsEnabled = true;
        UpdatePlayTime();
        _activeHomeMatch = null;
        _forceBlackBackground = false;
        // 新游戏元数据与解码器准备期间保留旧背景，资讯立即清空，避免旧内容串到新游戏。
        HomeContentPanel.SetContent(null);
        SetNewsAvailable(false);
        ApplyLaunchMode(game.HomeLaunchModeId);
        StartGameButton.IsEnabled = true;
        ApplyLayoutProfile(game.HomeLayoutProfileId);

        // 匹配用户填写的真实游戏 EXE；无法识别时再按路径中的官方游戏目录匹配。
        // Steam AppID 和预设显示名都不参与首页来源选择。
        _homeContentCancellation?.Cancel();
        _activeHomeRequest = null;
        _activeHomeMatch = null;
        if (!SupportedGameRegistry.TryMatch(game.ClientExePath, game.InstallDir, out var match))
        {
            _currentHomeContent = null;
            HomeContentPanel.SetContent(null);
            ResetBackgroundToAppearance();
            return;
        }
        _activeHomeMatch = match;
        if (IsLoaded) RefreshResources();

        _homeContentCancellation = new CancellationTokenSource();
        try
        {
            var request = new HomeContentRequest
            {
                GameId = match.GameId,
                ExecutablePath = game.ClientExePath,
                InstallDirectory = game.InstallDir,
                CacheFolderName = SupportedGameRegistry.GetCacheFolderName(match, game.ClientExePath, game.InstallDir),
                ProviderId = "auto",
                Locale = "zh-CN",
                // Python 使用同一映射表独立选择 Provider；此处选项用于缓存版本区分。
                ProviderOptions = match.ProviderOptions
            };
            _activeHomeRequest = request;
            if (App.WorkerStartupTask is { } workerStartup)
                await workerStartup;
            if (_navigatedAway || !ReferenceEquals(_activeHomeRequest, request)) return;
            var currentSettings = _settingsService.Load();
            if (App.WorkerSpawner is { OwnsProcess: true, IsRunning: true } worker)
                currentSettings.HomeContentWorkerBaseUrl = worker.BaseUrl;
            else if (currentSettings.SpawnPythonWorkerOnLaunch
                && PythonWorkerSpawner.IsLoopbackBaseUrl(currentSettings.HomeContentWorkerBaseUrl))
                // Worker 启动失败时仍走缓存服务，但绝不连接可能过期的旧端口。
                currentSettings.HomeContentWorkerBaseUrl = App.WorkerSpawner?.BaseUrl
                    ?? "http://127.0.0.1:1";
            var service = HomeContentServiceFactory.Instance.GetOrCreate(currentSettings);
            if (!ReferenceEquals(service, _homeContentService))
            {
                if (_homeContentService is IHomeContentRefreshSource previous)
                    previous.ContentRefreshed -= HomeContentService_ContentRefreshed;
                _homeContentService = service;
                if (IsLoaded && service is IHomeContentRefreshSource next)
                    next.ContentRefreshed += HomeContentService_ContentRefreshed;
            }
            var result = await _homeContentService.GetAsync(request, _homeContentCancellation.Token);
            if (_navigatedAway || !ReferenceEquals(_activeHomeRequest, request)) return;
            _currentHomeContent = _videoVariantSelector.Select(request, result.Content);
            HomeContentPanel.SetContent(_currentHomeContent, match.NewsCategoryLabels, match.NewsCategoryOrder);
            ApplyHomeAppearance();
            if (result.IsStale)
                _logService.AddLog("[首页缓存] 已立即显示本地缓存，正在后台刷新最新内容");
        }
        catch (OperationCanceledException)
        {
            // 快速切换游戏时忽略上一请求的取消结果，避免旧内容覆盖当前游戏。
        }
        catch (Exception ex)
        {
            if (_navigatedAway || _currentGame != game) return;
            _logService.AddLog($"[首页内容] 切换游戏失败：{ex.Message}");
            ResetBackgroundToAppearance();
        }
    }

    private void ResetBackgroundToAppearance()
    {
        _forceBlackBackground = false;
        _homeBackdrop.Show(_homeBackdropOwner, null, false);
        // 未匹配安装文件时也把资讯 + 轮播藏起来，避免上一个游戏的真实数据
        // 残留在未验证游戏的窗口上；切回适配游戏时由 ApplyHomeAppearance 恢复。
        _currentHomeContent = null;
        HomeContentPanel.SetContent(null);
        SetNewsAvailable(false);
    }

    private void HomeContentService_ContentRefreshed(object? sender, HomeContentRefreshedEventArgs e)
    {
        // Worker 下载可晚于下一次切换；请求哈希与引用都匹配才允许刷新当前页面。
        var active = _activeHomeRequest;
        if (active is null || HomeCacheKey.Create(active) != HomeCacheKey.Create(e.Request))
            return;

        DispatcherQueue.TryEnqueue(() =>
        {
            if (_navigatedAway || _activeHomeRequest != active || !IsLoaded) return;
            _currentHomeContent = _videoVariantSelector.Select(active, e.Result.Content);
            HomeContentPanel.SetContent(_currentHomeContent, _activeHomeMatch?.NewsCategoryLabels,
                _activeHomeMatch?.NewsCategoryOrder);
            ApplyHomeAppearance();
        });
    }

    private void HomeDisplayMenuItem_Click(object sender, Microsoft.UI.Xaml.RoutedEventArgs e)
    {
        var profile = _appearanceService.Settings.GetEffective(AppearancePageIds.Home);
        profile.ShowHomeAnimation = ShowHomeAnimationItem.IsChecked;
        profile.ShowHomeNews = ShowHomeNewsItem.IsChecked;
        _appearanceService.Preview();
        if (!_appearanceService.Save())
            _logService.AddLog("[首页显示] 设置保存失败，本次运行仍使用当前选择");
    }

    private bool _newsAvailable;
    private bool _foldNews;

    private void NewsToggle_Click(object sender, RoutedEventArgs e) => SetNewsAvailable(_newsAvailable);

    private void SetNewsAvailable(bool available)
    {
        _newsAvailable = available;
        if (!available || !_foldNews) NewsToggle.IsChecked = false;
        NewsToggle.Visibility = available && _foldNews ? Visibility.Visible : Visibility.Collapsed;
        NewsPanel.Visibility = available && (!_foldNews || NewsToggle.IsChecked == true)
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ApplyLayoutProfile(string? profileId)
    {
        _activeLayoutProfileId = profileId;
        if (XamlRoot is not { } root || root.Size.Width <= 0 || root.Size.Height <= 0 ||
            ActualWidth <= 0 || ActualHeight <= 0) return;

        var p = _layoutProfiles.Resolve(profileId);
        var layout = HomeLayoutMetrics.Calculate(p, root.Size.Width, root.Size.Height,
            root.RasterizationScale, ActualWidth, ActualHeight);
        bool compact = layout.Compact;
        bool iconsOnly = layout.FoldNews;
        double s = layout.Scale;
        _foldNews = layout.FoldNews;
        SetNewsAvailable(_newsAvailable);

        NewsPanel.Width = layout.NewsWidth;
        NewsPanel.Height = layout.NewsHeight;
        NewsPanel.Margin = new Thickness(layout.NewsLeft, 0, 0, layout.NewsBottom);
        // 常规布局保留原有 Viewbox 设计画布。紧凑时直接按 DIP 排版，留出可滚动的新闻区。
        HomeContentPanel.LayoutWidth = compact ? layout.NewsWidth : p.NewsWidth;
        HomeContentPanel.LayoutHeight = compact ? layout.NewsHeight : p.NewsHeight;
        HomeContentPanel.BannerHeight = compact
            ? Math.Max(0, Math.Min(layout.NewsWidth * p.NewsHeroHeight / p.NewsWidth, layout.NewsHeight - 126))
            : p.NewsHeroHeight;

        LaunchDock.Margin = new Thickness(0, 0, layout.LaunchRight, layout.LaunchBottom);
        LaunchDock.Spacing = compact ? 8 : 12;
        LaunchButtonRow.Spacing = compact ? 0 : 12 * s;
        PlayTimeButton.Width = iconsOnly ? 44 : compact ? 100 : p.StartButtonWidth * s;
        StartGameButton.Width = iconsOnly ? 108 : compact ? 144 : p.StartButtonWidth * s;
        LaunchMenuButton.Width = compact ? 48 : p.LaunchMenuButtonWidth * s;
        double height = compact ? 44 : p.StartButtonHeight * s;
        PlayTimeButton.Height = StartGameButton.Height = LaunchMenuButton.Height = height;
        double radius = height / 2;
        PlayTimeButton.CornerRadius = PlayTimeButtonBackground.CornerRadius =
            LaunchButtonGroupBackground.CornerRadius = new CornerRadius(radius);
        StartGameButton.CornerRadius = StartGameButtonBackground.CornerRadius =
            new CornerRadius(radius, 0, 0, radius);
        LaunchMenuButton.CornerRadius = new CornerRadius(0, radius, radius, 0);

        PlayTimeIconBox.Visibility = !compact || iconsOnly ? Visibility.Visible : Visibility.Collapsed;
        PlayTimeText.Visibility = iconsOnly ? Visibility.Collapsed : Visibility.Visible;
        StartGameIconBox.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        PlayTimeText.FontSize = StartGameText.FontSize = compact ? 15 : 22;
        LaunchMenuIcon.FontSize = compact ? 20 : 26;
        foreach (var element in new FrameworkElement[] { PlayTimeButtonContent, StartGameButtonContent, LaunchMenuIcon })
        {
            element.RenderTransformOrigin = new Windows.Foundation.Point(0.5, 0.5);
            element.RenderTransform = compact ? null : new ScaleTransform { ScaleX = s, ScaleY = s };
        }
    }

    private void LaunchModeMenuItem_Click(object sender, Microsoft.UI.Xaml.RoutedEventArgs e)
    {
        var mode = ReferenceEquals(sender, DirectCnLaunchModeItem)
            ? HomeLaunchModeIds.DirectCn
            : ReferenceEquals(sender, SteamInternationalLaunchModeItem)
                ? HomeLaunchModeIds.SteamInternational
                : HomeLaunchModeIds.SteamCn;
        ApplyLaunchMode(mode);

        if (_currentGame is not { } game)
            return;

        var updated = game.Clone();
        updated.HomeLaunchModeId = mode;
        if (CustomManifestService.Instance.Update(updated))
        {
            _currentGame = updated;
            _logService.AddLog($"[首页启动] 已保存启动方式：{GetLaunchModeName(mode)}");
        }
        else
        {
            _logService.AddLog("[首页启动] 启动方式保存失败，本次页面内仍使用当前选择");
            game.HomeLaunchModeId = mode;
        }
        ResetResources();
        RefreshResources();
    }

    private async void StartGameButton_Click(object sender, Microsoft.UI.Xaml.RoutedEventArgs e)
    {
        var game = _currentGame;
        if (game is null)
            return;

        StartGameButton.IsEnabled = false;
        StartGameText.Text = "正在启动";
        try
        {
            if (_gameUpdatesEnabled && _resourceCheck?.NeedsClient == true)
            {
                _resources.OpenLauncher(game.LauncherExePath.Trim());
                _returnFromLauncher = true;
                return;
            }
            var mode = game.HomeLaunchModeId;
            var result = mode switch
            {
                HomeLaunchModeIds.DirectCn => _directGameLaunchService.Launch(game),
                HomeLaunchModeIds.SteamInternational =>
                    _steamLaunchService.LaunchInternational(_settingsService.Load(), game),
                _ => _steamLaunchService.Launch(_settingsService.Load(), game),
            };
            _logService.AddLog($"[首页启动] {result.Message}");
            if (result.IsSuccess)
            {
                PlayTimeService.Instance.NoteLaunch(game.Id, mode);
            }
            if (!result.IsSuccess)
                await ShowInfoAsync(result.Message);
        }
        catch (Exception ex)
        {
            await ShowInfoAsync(ex.Message);
        }
        finally
        {
            RenderResourceButton();
            StartGameButton.IsEnabled = _currentGame is not null;
        }
    }

    private void ApplyLaunchMode(string? mode)
    {
        var normalized = HomeLaunchModeIds.IsSupported(mode) ? mode! : HomeLaunchModeIds.SteamCn;
        SteamCnLaunchModeItem.IsChecked = normalized == HomeLaunchModeIds.SteamCn;
        DirectCnLaunchModeItem.IsChecked = normalized == HomeLaunchModeIds.DirectCn;
        SteamInternationalLaunchModeItem.IsChecked = normalized == HomeLaunchModeIds.SteamInternational;
    }

    private static string GetLaunchModeName(string mode) => mode switch
    {
        HomeLaunchModeIds.DirectCn => "国服",
        HomeLaunchModeIds.SteamInternational => "Steam 玩国际服",
        _ => "Steam 玩国服",
    };

    private void UpdatePlayTime()
    {
        var game = _currentGame;
        if (game is null) return;
        var sessions = PlayTimeService.Instance.GetSessions(game.Id);
        var total = TimeSpan.FromTicks(sessions.Sum(x => (x.EndedAt - x.StartedAt).Ticks));
        PlayTimeText.Text = PlayTimeStatsDialog.Format(total);
    }

    private async void PlayTimeButton_Click(object sender, Microsoft.UI.Xaml.RoutedEventArgs e)
    {
        if (_currentGame is not { } game) return;
        var dialog = new PlayTimeStatsDialog(game.Id) { XamlRoot = XamlRoot };
        await dialog.ShowAsync();
        UpdatePlayTime();
    }

    private void LaunchButtonGroup_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        LaunchButtonGroupBackground.Background = CreateBrush(0xFF, 0xFF, 0xD2, 0x1F);
        StartGameButton.Foreground = CreateBrush(0xFF, 0x17, 0x17, 0x17);
        StartGamePlayIcon.Foreground = CreateBrush(0xFF, 0x27, 0x2B, 0x32);
        LaunchMenuIcon.Foreground = CreateBrush(0xFF, 0x27, 0x2B, 0x32);
    }

    private void PlayTimeButton_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        PlayTimeButtonBackground.Background = CreateBrush(0xFF, 0xFF, 0xD2, 0x1F);
        PlayTimeButton.Foreground = CreateBrush(0xFF, 0x17, 0x17, 0x17);
        PlayTimeIcon.Foreground = CreateBrush(0xFF, 0x27, 0x2B, 0x32);
    }

    private void PlayTimeButton_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        PlayTimeButtonBackground.Background = CreateBrush(0x18, 0x35, 0x39, 0x41);
        PlayTimeButton.Foreground = CreateBrush(0xFF, 0xFF, 0xFF, 0xFF);
        PlayTimeIcon.Foreground = CreateBrush(0xFF, 0xFF, 0xFF, 0xFF);
    }

    private void LaunchButtonGroup_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        LaunchButtonGroupBackground.Background = CreateBrush(0x18, 0x35, 0x39, 0x41);
        StartGameButton.Foreground = CreateBrush(0xFF, 0xFF, 0xFF, 0xFF);
        StartGamePlayIcon.Foreground = CreateBrush(0xFF, 0xFF, 0xFF, 0xFF);
        LaunchMenuIcon.Foreground = CreateBrush(0xFF, 0xFF, 0xFF, 0xFF);
    }

    private async Task ShowInfoAsync(string message)
    {
        var dialog = new ContentDialog
        {
            Title = "无法启动游戏",
            Content = message,
            CloseButtonText = "确定",
            XamlRoot = XamlRoot,
        };
        await dialog.ShowAsync();
    }

    private static SolidColorBrush CreateBrush(byte alpha, byte red, byte green, byte blue) =>
        new(Windows.UI.Color.FromArgb(alpha, red, green, blue));
}
