using Microsoft.UI.Dispatching;
using SteamCNGameLauncher.Models;
using System.Diagnostics;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Media.Core;
using Windows.Media.Playback;
using SteamCNGameLauncher.Services;
using SteamCNGameLauncher.Services.Home;

namespace SteamCNGameLauncher;

public sealed partial class MainWindow
{
    private static readonly bool UseOriginalHomeVideoForDiagnostics =
        Environment.GetEnvironmentVariable("STEAMCN_HOME_VIDEO_ORIGINAL") == "1";
    private readonly AppearanceService _appearance = AppearanceService.Instance;
    private readonly HashSet<string> _missingBackgrounds = new(StringComparer.OrdinalIgnoreCase);
    private string _loadedBackground = "";
    private int _backgroundRequest;
    private readonly SolidColorBrush _paneBrush = new();
    private readonly SolidColorBrush _expandedPaneBrush = new();
    private readonly SolidColorBrush _contentBrush = new();
    private readonly HomeBackdropCoordinator _homeBackdrop = HomeBackdropCoordinator.Instance;
    private readonly MediaPlayer?[] _videoPlayers = new MediaPlayer?[2];
    private readonly string[] _videoKeys = ["", ""];
    private readonly string[] _videoSources = ["", ""];
    private readonly bool[] _videoReady = new bool[2];
    private readonly bool[] _videoFrameReady = new bool[2];
    private HomeVideoMetrics? _sample;
    private readonly CancellationTokenSource?[] _rateProbes = new CancellationTokenSource?[2];
    private readonly double[] _webmRates = new double[2];
    private long _lastVideoReport;
    private int _activeRequest;
    private bool _skipResumeGap;
    private double _sourceFps;
    private bool _warmingUp;
    private long _lastViewportCheck;
    private bool _limitVideoSurface;
    private HomeVideoRenderPolicy _videoPolicy = new();
    private HomeVideoMode VideoMode => _appearance.Settings.GetEffective(AppearancePageIds.Home).VideoMode;
    private readonly HashSet<string> _needsCompatibility = new(StringComparer.OrdinalIgnoreCase);
    private readonly TimeSpan[] _videoLastFramePositions = [TimeSpan.Zero, TimeSpan.Zero];
    private HomeVideoFrameRenderer? _videoFrameRenderer;
    private int _activeVideoSlot = -1;
    private int _pendingVideoSlot = -1;
    private bool _loopStandby;
    private bool _loopPlaying;
    private bool _loopAttempted;
    private TimeSpan _activeDuration;
    private int _transitionOldSlot = -1;
    private DispatcherTimer? _videoTransitionTimer;
    private DateTimeOffset _videoTransitionStartedAt;
    private float _videoTransitionProgress;
    private DispatcherTimer? _videoTransitionCleanupTimer;
    private DispatcherTimer? _videoLoopTransitionTimer;
    private DateTimeOffset _videoLoopTransitionStartedAt;
    private float _videoLoopTransitionProgress;
    private CancellationTokenSource? _videoOptimizationCancellation;
    private string _optimizingSource = "";
    private string _optimizingKey = "";
    private HomeBackdropState _homeBackdropState = HomeBackdropState.Inactive;
    private int _videoRequest;
    private DispatcherTimer? _pendingVideoTimer;
    private HomeVideoReadinessGate? _pendingVideoReadiness;
    private bool _closingHomeMedia;
    private bool _homeMediaSuspendedForTray;
    private DispatcherTimer? _trayResumeTimer;

    private void InitializeAppearance()
    {
        _paneBrush.Color = Colors.Transparent;
        _expandedPaneBrush.Color = Colors.Transparent;
        NavView.Resources["NavigationViewDefaultPaneBackground"] = _paneBrush;
        NavView.Resources["NavigationViewExpandedPaneBackground"] = _expandedPaneBrush;
        NavView.Resources["NavigationViewContentBackground"] = _contentBrush;
        // NavigationView 模板会单独绘制 SplitView 和内容网格的细边线；只把底色设透明
        // 仍会留下轮廓，因此两个模板边框都需要显式置零。
        NavView.Resources["NavigationViewBorderThickness"] = new Thickness(0);
        NavView.Resources["NavigationViewContentGridBorderThickness"] = new Thickness(0);
        NavView.Resources["NavigationViewMinimalContentGridBorderThickness"] = new Thickness(0);
        _videoFrameRenderer = new HomeVideoFrameRenderer(HomeBackdropVideoFrame);
        _homeBackdrop.Changed += ApplyHomeBackdrop;
        _appearance.Changed += ApplyAppearance;
        WindowRoot.ActualThemeChanged += (_, _) => ApplyAppearance();
        Closed += (_, _) =>
        {
            _appearance.Changed -= ApplyAppearance;
            _homeBackdrop.Changed -= ApplyHomeBackdrop;
            PrepareHomeMediaForClose();
            ++_backgroundRequest;
        };
        ApplyAppearance();
    }

    private async void ApplyAppearance()
    {
        if (_closingHomeMedia) return;
        // 解码可能晚于下一次切图完成，仅允许最后一次请求更新背景。
        var request = ++_backgroundRequest;
        var settings = _appearance.CurrentProfile;
        var cardBrush = (SolidColorBrush)Application.Current.Resources["AppearanceCardBackground"];
        var cardColor = ((SolidColorBrush)Application.Current.Resources["CardBackgroundFillColorDefaultBrush"]).Color;
        if (settings.CardOpacity is double opacity && double.IsFinite(opacity))
            cardColor.A = (byte)Math.Round(Math.Clamp(opacity, 0, 1) * 255);
        // 只改变底色画刷，卡片内的文字与输入控件不会一起变透明。
        cardBrush.Color = cardColor;
        var enabled = settings.Enabled && !string.IsNullOrEmpty(settings.SelectedImage);
        if (enabled && _loadedBackground != settings.SelectedImage)
        {
            var name = settings.SelectedImage;
            try
            {
                if (!File.Exists(_appearance.GetImagePath(name)))
                {
                    enabled = false;
                    if (_missingBackgrounds.Add(name))
                        LogService.Instance.AddLog("自定义背景图片不存在，已恢复默认外观。");
                }
                else
                {
                    _missingBackgrounds.Remove(name);
                    var bitmap = await _appearance.LoadImageAsync(name, 1920);
                    if (request != _backgroundRequest) return;
                    BackgroundImage.Source = bitmap;
                    _loadedBackground = name;
                }
            }
            catch (Exception ex)
            {
                if (request != _backgroundRequest) return;
                enabled = false;
                LogService.Instance.AddLog($"背景图片无法加载，已恢复默认外观：{ex.Message}");
            }
        }
        if (!enabled)
        {
            BackgroundImage.Source = null;
            _loadedBackground = "";
        }
        BackgroundImage.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
        var options = settings.Current;
        BackgroundImage.Opacity = double.IsFinite(options.Opacity) ? Math.Clamp(options.Opacity, 0, 1) : 0.6;
        BackgroundOverlay.Opacity = double.IsFinite(options.OverlayOpacity) ? Math.Clamp(options.OverlayOpacity, 0, 1) : 0.25;
        BackgroundImage.Stretch = options.Stretch switch
        {
            "Uniform" => Stretch.Uniform,
            "Fill" => Stretch.Fill,
            _ => Stretch.UniformToFill
        };
        // 遮罩仅服务于用户自定义图片；首页动画播放时隐藏遮罩以保留原始亮度。
        BackgroundOverlay.Visibility = enabled && !_homeBackdropState.IsActive
            ? Visibility.Visible : Visibility.Collapsed;
        var pageBrush = (SolidColorBrush)Application.Current.Resources["AppearancePageBackground"];
        var defaultPage = (SolidColorBrush)Application.Current.Resources["SolidBackgroundFillColorSecondaryBrush"];
        var windowBackdropActive = enabled || _homeBackdropState.IsActive;
        pageBrush.Color = windowBackdropActive ? Colors.Transparent : defaultPage.Color;
        _contentBrush.Color = windowBackdropActive ? Colors.Transparent
            : ((SolidColorBrush)Application.Current.Resources["NavigationViewContentBackground"]).Color;
        // 侧边栏黑色底层与导航图标分离，透明度滑块只控制黑底，不使图标一起变淡。
        var sidebarProfile = _appearance.SidebarPreviewPageId is { } previewPage
            ? _appearance.Settings.GetEffective(previewPage) : settings;
        var sidebarOpacity = double.IsFinite(sidebarProfile.SidebarOpacity)
            ? Math.Clamp(sidebarProfile.SidebarOpacity, 0d, 1d) : 1d;
        SidebarBackdrop.Opacity = sidebarOpacity;
    }

    private void ApplyHomeBackdrop(HomeBackdropState state)
    {
        if (_closingHomeMedia) return;
        _homeBackdropState = state;
        if (!state.IsActive)
        {
            StopHomeBackdrop();
            ApplyAppearance();
            return;
        }

        if (state.ForceBlack)
        {
            StopHomeBackdrop();
            HomeBackdropBlack.Visibility = Visibility.Visible;
            ApplyAppearance();
            return;
        }

        if (state.IsHolding)
        {
            // 游戏选择已变化，但新来源尚未返回；旧动画继续播放，避免加载期间看起来卡死。
            CancelPendingVideo();
            FinishVideoTransition();
            if (_activeVideoSlot >= 0 && !_homeMediaSuspendedForTray)
                _videoPlayers[_activeVideoSlot]?.Play();
            return;
        }

        // 视频与海报之下始终保留黑底，媒体源切换时不会露出窗口主题的白色底色。
        HomeBackdropBlack.Visibility = Visibility.Visible;
        var videoSource = IsMediaFile(state.Background?.LocalPath, ".mp4", ".webm")
            ? state.Background?.LocalPath : state.Background?.VideoUrl;
        if (!state.PlayAnimation || !TryResolveMediaUri(videoSource, out var videoUri))
        {
            StopHomeBackdropVideo();
            ShowHomeBackdropImage(state.Background);
            // 未适配或没有可用媒体时，让底层外观图片露出。
            HomeBackdropBlack.Visibility = HomeBackdropImage.Visibility == Visibility.Visible
                ? Visibility.Visible : Visibility.Collapsed;
            ApplyAppearance();
            return;
        }

        var originalPath = videoUri.IsFile ? videoUri.LocalPath : null;
        // 远程 URL 充当动画稳定身份：下载完成后地址从 HTTPS 变为本地文件，
        // 不能因此重新启动同一段动画；优化版 MP4 可以更换同一播放器的媒体源。
        var key = HomeVideoIdentity.Create(state.Background, videoUri);
        if (!videoUri.IsFile)
        {
            // 媒体缓存完成前只显示当前版本海报。远程 MP4 尚未经过兼容性检测，
            // 直接交给 Media Foundation 可能在原生解码/合成层导致整个进程崩溃。
            StopHomeBackdropVideo();
            ShowHomeBackdropImage(state.Background);
            HomeBackdropBlack.Visibility = HomeBackdropImage.Visibility == Visibility.Visible
                ? Visibility.Visible : Visibility.Collapsed;
            ApplyAppearance();
            return;
        }

        // 安装目录里的 MP4 不参与缓存转码，也不会写入兼容性记录。
        // 直接走下方的播放器复用判断，避免缓存和刷新结果反复重启同一动画。
        if (!UseOriginalHomeVideoForDiagnostics && originalPath is not null
            && HomeVideoOptimizationService.IsEligible(originalPath))
        {
            var webm = Path.GetExtension(originalPath).Equals(".webm", StringComparison.OrdinalIgnoreCase);
            if ((!webm || VideoMode == HomeVideoMode.Performance || _needsCompatibility.Contains(originalPath))
                && HomeVideoOptimizationService.Instance.FindOptimized(originalPath) is { } optimized)
            {
                videoUri = new Uri(optimized);
            }
            else if ((webm && _needsCompatibility.Contains(originalPath))
                || (!webm && !HomeVideoOptimizationService.Instance.IsKnownCompatibleMp4(originalPath)))
            {
                PrepareCompatibleVideoAsync(originalPath, key);
                ApplyAppearance();
                return;
            }
        }

        var source = videoUri.IsFile ? videoUri.LocalPath : videoUri.AbsoluteUri;
        if ((_activeVideoSlot >= 0 && _videoKeys[_activeVideoSlot] == key && _videoSources[_activeVideoSlot] == source)
            || (_pendingVideoSlot >= 0 && _videoKeys[_pendingVideoSlot] == key && _videoSources[_pendingVideoSlot] == source))
        {
            if (_pendingVideoSlot < 0 && _activeVideoSlot >= 0 && !_homeMediaSuspendedForTray)
                _videoPlayers[_activeVideoSlot]?.Play();
            ApplyAppearance();
            return;
        }
        if (_activeVideoSlot < 0) ShowHomeVideoCover(state.Background);
        else HideHomeVideoCover();
        StageHomeVideo(videoUri, key);
        ApplyAppearance();
    }

    private async void PrepareCompatibleVideoAsync(string source, string key)
    {
        if (_videoOptimizationCancellation is { IsCancellationRequested: false }
            && _optimizingSource == source && _optimizingKey == key) return;
        _videoOptimizationCancellation?.Cancel();
        _videoOptimizationCancellation?.Dispose();
        var cancellation = new CancellationTokenSource();
        _videoOptimizationCancellation = cancellation;
        _optimizingSource = source;
        _optimizingKey = key;

        // 兼容性转换期间保留并继续播放旧动画；首次进入首页时才用当前游戏海报兜底。
        CancelPendingVideo();
        FinishVideoTransition();
        if (_activeVideoSlot < 0)
            ShowHomeVideoCover(_homeBackdropState.Background);
        try
        {
            var optimized = await HomeVideoOptimizationService.Instance.OptimizeAsync(source, cancellation.Token);
            if (cancellation.IsCancellationRequested || _closingHomeMedia) return;
            // await 已回到 UI 线程，在释放单飞标记前完成切换。
            if (!_homeBackdropState.IsActive || _homeBackdropState.IsHolding || !_homeBackdropState.PlayAnimation
                || !HomeVideoIdentity.Matches(_homeBackdropState.Background, key)) return;
            if (optimized is null && _needsCompatibility.Contains(source))
            {
                StopHomeBackdropVideo(cancelOptimization: false);
                ShowHomeBackdropImage(_homeBackdropState.Background);
                return;
            }
            if (optimized is not null)
                LogService.Instance.AddLog("[首页背景] 兼容动画已生成，正在启动播放器");
            StageHomeVideo(new Uri(optimized ?? source), key);
        }
        catch (OperationCanceledException) { }
        finally
        {
            if (ReferenceEquals(_videoOptimizationCancellation, cancellation))
            {
                _videoOptimizationCancellation = null;
                _optimizingSource = "";
                _optimizingKey = "";
                cancellation.Dispose();
            }
        }
    }

    private void ShowHomeBackdropImage(Models.Home.HomeBackground? background)
    {
        HomeBackdropImage.Source = null;
        HomeBackdropImage.Visibility = Visibility.Collapsed;
        var candidate = IsMediaFile(background?.LocalPath, ".jpg", ".jpeg", ".png", ".webp", ".gif")
            ? background?.LocalPath : background?.ImageUrl;
        if (!TryResolveMediaUri(candidate, out var imageUri)) return;
        try
        {
            HomeBackdropImage.Source = new BitmapImage(imageUri);
            HomeBackdropImage.Visibility = Visibility.Visible;
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog($"[首页背景] 静态背景无法显示：{ex.Message}");
        }
    }

    private void ShowHomeVideoCover(Models.Home.HomeBackground? background)
    {
        HomeVideoLoadingBlack.Visibility = Visibility.Visible;
        HomeVideoLoadingImage.Source = null;
        HomeVideoLoadingImage.Visibility = Visibility.Collapsed;
        var candidate = IsMediaFile(background?.LocalPath, ".jpg", ".jpeg", ".png", ".webp", ".gif")
            ? background?.LocalPath : background?.ImageUrl;
        if (!TryResolveMediaUri(candidate, out var imageUri)) return;
        try
        {
            HomeVideoLoadingImage.Source = new BitmapImage(imageUri);
            HomeVideoLoadingImage.Visibility = Visibility.Visible;
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog($"[首页背景] 切换海报无法显示：{ex.Message}");
        }
    }

    private void HideHomeVideoCover()
    {
        HomeVideoLoadingImage.Visibility = Visibility.Collapsed;
        HomeVideoLoadingImage.Source = null;
        HomeVideoLoadingBlack.Visibility = Visibility.Collapsed;
    }

    private void StageHomeVideo(Uri uri, string key, bool standby = false)
    {
        var previousKey = _pendingVideoSlot >= 0 ? _videoKeys[_pendingVideoSlot]
            : _activeVideoSlot >= 0 ? _videoKeys[_activeVideoSlot] : "";
        if (previousKey != key && _optimizingKey != key)
        {
            _videoOptimizationCancellation?.Cancel();
            _videoOptimizationCancellation?.Dispose();
            _videoOptimizationCancellation = null;
            _optimizingSource = "";
            _optimizingKey = "";
        }
        if (!standby) FinishVideoTransition();
        CancelPendingVideo();
        _loopStandby = standby;
        var oldSlot = _activeVideoSlot;
        var slot = oldSlot == 0 ? 1 : 0;
        if (_videoPlayers[slot] != null) DisposeVideoSlot(slot);
        var request = ++_videoRequest;
        _pendingVideoSlot = slot;
        _videoKeys[slot] = key;
        _videoSources[slot] = uri.IsFile ? uri.LocalPath : uri.AbsoluteUri;
        _videoReady[slot] = false;
        _videoFrameReady[slot] = false;
        _videoLastFramePositions[slot] = TimeSpan.Zero;
        _pendingVideoReadiness = standby ? null : new HomeVideoReadinessGate();
        if (UseOriginalHomeVideoForDiagnostics && uri.IsFile &&
            Path.GetExtension(uri.LocalPath).Equals(".webm", StringComparison.OrdinalIgnoreCase))
            LogService.Instance.AddLog("[首页背景] 诊断模式：播放原始 WebM 视频");
        if (!standby) LogService.Instance.AddLog($"[首页背景] 准备动画：{(uri.IsFile ? Path.GetFileName(uri.LocalPath) : "远程视频")}，请求={request}");
        try
        {
            _videoStageStart = Stopwatch.GetTimestamp();
            // 独立渲染路径由备用播放器预读，避免同时预取第二个播放列表项。
            EnsureVideoRenderer();
            var usePlaylist = _swapVideo == null && uri.IsFile && Path.GetExtension(uri.LocalPath)
                .Equals(".mp4", StringComparison.OrdinalIgnoreCase);
            var player = new MediaPlayer
            {
                IsLoopingEnabled = !usePlaylist,
                IsVideoFrameServerEnabled = true,
                AutoPlay = false,
            };
            _videoPlayers[slot] = player;
            if (_swapVideo is { } swap)
            {
                ConfigureVideoOutput(true);
                swap.Register(slot, player, standby);
                if (!_homeMediaSuspendedForTray) _videoControl.Start();
            }
            player.MediaOpened += (_, _) => DispatcherQueue.TryEnqueue(() => OnHomeVideoOpened(player, slot, request));
            var frames = new HomeVideoFrameQueue();
            var dispatcher = DispatcherQueue;
            var startup = Stopwatch.GetTimestamp();
            DispatcherQueueHandler present = () => CopyAndPresentHomeVideoFrame(player, slot, frames.BeginCopy());
            Action draw = () => _swapVideo?.Copy(player, slot, frames.BeginCopy());
            player.VideoFrameAvailable += (_, _) =>
            {
                if (!frames.TryQueue()) return;
                if (_swapVideo is { } worker)
                {
                    if (!worker.QueueFrame(draw)) frames.Release();
                    return;
                }
                // 启动期让视频帧优先于普通刷新任务，队列仍然只保留一个待处理回调。
                var priority = Stopwatch.GetElapsedTime(startup).TotalSeconds < 5
                    ? DispatcherQueuePriority.High : DispatcherQueuePriority.Normal;
                if (!dispatcher.TryEnqueue(priority, present)) frames.Release();
            };
            player.MediaFailed += (_, args) =>
            {
                var message = args.ErrorMessage;
                DispatcherQueue.TryEnqueue(() => OnHomeVideoFailed(player, slot, request, message));
            };
            player.MediaEnded += (_, _) => DispatcherQueue.TryEnqueue(() =>
                OnHomeVideoFailed(player, slot, request, "动画意外结束，未能继续循环播放。"));
            if (usePlaylist)
            {
                // 两个相同播放项让本地 MP4 的下一轮提前预读，避免片尾重新 seek 的停顿。
                var playlist = new MediaPlaybackList
                {
                    AutoRepeatEnabled = true,
                    MaxPrefetchTime = TimeSpan.FromMilliseconds(800),
                };
                playlist.Items.Add(new MediaPlaybackItem(MediaSource.CreateFromUri(uri)));
                playlist.Items.Add(new MediaPlaybackItem(MediaSource.CreateFromUri(uri)));
                player.Source = playlist;
            }
            else
            {
                player.Source = new MediaPlaybackItem(MediaSource.CreateFromUri(uri));
            }
            if (!standby && !_homeMediaSuspendedForTray) player.Play();
            if (uri.IsFile && uri.LocalPath.EndsWith(".webm", StringComparison.OrdinalIgnoreCase))
            {
                var probe = _rateProbes[slot] = new CancellationTokenSource();
                _ = ProbeWebmAsync(uri.LocalPath, slot, request, probe.Token);
            }
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog($"[首页背景] 动画无法播放：{ex.Message}");
            CancelPendingVideo();
            if (oldSlot >= 0 && !_homeMediaSuspendedForTray) _videoPlayers[oldSlot]?.Play();
        }
    }

    private async Task ProbeWebmAsync(string source, int slot, int request, CancellationToken token)
    {
        try
        {
            var rate = await Task.Run(() => HomeVideoOptimizationService.Instance.GetWebmRateAsync(source, token), token);
            if (token.IsCancellationRequested || _closingHomeMedia || rate <= 0) return;
            _webmRates[slot] = rate;
            if (slot == _activeVideoSlot) _sourceFps = rate;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            LogService.Instance.AddLog($"[首页背景] WebM 帧率读取失败，请求={request}：{ex.Message}");
        }
    }

    private void CopyAndPresentHomeVideoFrame(MediaPlayer player, int slot,
        (long QueuedAt, double CallbackGap, int Merged) timing)
    {
        try
        {
            var begin = Stopwatch.GetTimestamp();
            // 预加载请求号会在刷新时变化，仍在显示的播放器继续接收帧。
            if (_closingHomeMedia || _homeMediaSuspendedForTray
                || (slot != _activeVideoSlot && slot != _pendingVideoSlot)
                || !ReferenceEquals(_videoPlayers[slot], player)) return;
            var session = player.PlaybackSession;
            var width = session.NaturalVideoWidth;
            var height = session.NaturalVideoHeight;
            if (width == 0 || height == 0 || _videoFrameRenderer is null) return;

            var position = session.Position;
            var previousPosition = _videoLastFramePositions[slot];
            var wrapped = slot == _activeVideoSlot
                && _transitionOldSlot < 0
                && previousPosition >= TimeSpan.FromSeconds(1)
                && position + TimeSpan.FromMilliseconds(500) < previousPosition;
            if (wrapped)
            {
                if (_loopStandby) CancelPendingVideo();
                _loopAttempted = false;
            }
            if (wrapped && _videoFrameRenderer.CaptureLoopHold(slot))
                BeginLoopFrameTransition();

            if (!_videoFrameRenderer.CopyFrame(player, slot, width, height)) return;
            // 首次显示前在海报下预热画布及缩放路径，不覆盖仍在播放的旧动画。
            if (!_videoFrameReady[slot] && _activeVideoSlot < 0)
            {
                ConfigureVideoOutput(force: true);
                _videoFrameRenderer.RenderSingle(slot);
            }
            _videoFrameReady[slot] = true;
            _videoLastFramePositions[slot] = position;
            if (slot == _pendingVideoSlot && _loopStandby && _loopPlaying && _activeVideoSlot >= 0)
            {
                // 接到下一轮真实帧后再交接。保留同一输出画布、统计窗口与自适应档位。
                var old = _activeVideoSlot;
                var hold = _videoFrameRenderer.CaptureLoopHold(old);
                _activeVideoSlot = slot;
                _pendingVideoSlot = -1;
                _loopStandby = _loopPlaying = _loopAttempted = false;
                _videoPlayers[old]?.Pause();
                if (hold) BeginLoopFrameTransition();
                wrapped = true;
                var retired = _videoPlayers[old];
                if (!DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
                {
                    if (ReferenceEquals(_videoPlayers[old], retired)) DisposeVideoSlot(old);
                })) DisposeVideoSlot(old);
            }
            if (slot != _activeVideoSlot) return;
            ConfigureVideoOutput();
            PresentCurrentHomeVideoFrame();
            ObserveVideoFrame(begin, timing, wrapped);
            if (_activeDuration > TimeSpan.Zero && !_homeBackdropState.IsHolding && _transitionOldSlot < 0
                && _videoOptimizationCancellation == null)
                PrepareLoopIfNeeded(slot, position);
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog($"[首页背景] 视频帧复制失败：{ex.Message}");
        }
    }

    private void PrepareLoopIfNeeded(int slot, TimeSpan position)
    {
        var remaining = _activeDuration - position;
        if (!_loopAttempted && _pendingVideoSlot < 0 && HomeVideoLoop.ShouldPrepare(_activeDuration, remaining))
        {
            _loopAttempted = true;
            StageHomeVideo(new Uri(_videoSources[slot]), _videoKeys[slot], standby: true);
        }
        if (!_loopStandby || _loopPlaying || !_videoReady[_pendingVideoSlot]
            || !HomeVideoLoop.ShouldStart(remaining)) return;
        _loopPlaying = true;
        _swapVideo?.ArmLoop(_pendingVideoSlot);
        _videoPlayers[_pendingVideoSlot]?.Play();
    }

    private void ConfigureVideoOutput(bool force = false)
    {
        var now = Stopwatch.GetTimestamp();
        if (!force && Stopwatch.GetElapsedTime(_lastViewportCheck, now).TotalMilliseconds < 300) return;
        var width = WindowRoot.ActualWidth;
        var height = WindowRoot.ActualHeight;
        if (width < 1 || height < 1) return;
        _lastViewportCheck = now;
        var dpi = WindowRoot.XamlRoot?.RasterizationScale ?? 1;
        var format = _videoPolicy.Select(width, height, dpi, _limitVideoSurface ? HomeVideoMode.Performance : VideoMode);
        if (_swapVideo is { } swap)
        {
            if (_swapFormat == format && _swapViewport == (width, height)) return;
            _swapFormat = format;
            _swapViewport = (width, height);
            swap.Configure(format, width, height);
            return;
        }
        if (_videoFrameRenderer is null || _videoFrameRenderer.Format == format) return;
        try
        {
            _videoFrameRenderer.Configure(format);
        }
        catch (Exception ex) when (format.Height > 1080 || format.Width > 1920)
        {
            LogService.Instance.AddLog($"[首页背景] 高分辨率画布创建失败，回退至性能模式：{ex.Message}");
            _limitVideoSurface = true;
            _videoFrameRenderer.Configure(_videoPolicy.Select(width, height, dpi, HomeVideoMode.Performance));
        }
    }

    private static double ReadVideoRate(MediaPlayer player)
    {
        try
        {
            var item = player.Source switch
            {
                MediaPlaybackList list => list.CurrentItem,
                MediaPlaybackItem single => single,
                _ => null
            };
            if (item is null || item.VideoTracks.Count == 0) return 0;
            var rate = item.VideoTracks[Math.Max(0, item.VideoTracks.SelectedIndex)].GetEncodingProperties().FrameRate;
            return rate.Denominator == 0 ? 0 : (double)rate.Numerator / rate.Denominator;
        }
        catch (Exception) { return 0; } // 部分解码器不提供帧率，此时不猜测目标帧率。
    }

    private void ResetVideoSample(bool warmup, long start = 0)
    {
        _warmingUp = warmup;
        _sample = new(start == 0 ? Stopwatch.GetTimestamp() : start);
        if (warmup) _lastVideoReport = _sample.Start;
    }

    private void ReportVideoSample(string reason, long now)
    {
        if (_sample is not { Count: > 0 } sample || _videoFrameRenderer is null) return;
        var output = _swapVideo == null ? _videoFrameRenderer.Format : _swapFormat;
        var backend = _swapVideo == null ? "ImageSource" : "SwapChain";
        var elapsed = Stopwatch.GetElapsedTime(sample.Start, now).TotalSeconds;
        var stages = _swapVideo == null ? $"UI复制绘制 {sample.MaxDraw:F1}"
            : $"复制 {sample.MaxCopy:F1}，绘制 {sample.MaxDraw:F1}，Present {sample.MaxPresent:F1}";
        var line = $"[首页背景] {backend} {reason} 请求={_activeRequest}，{VideoMode}，输出 {output.Width}×{output.Height}，源帧率 {_sourceFps:F2}，"
            + $"回调估算 {(sample.Count + sample.Merged) / elapsed:F1} 帧/秒，{elapsed:F1} 秒提交 {sample.Count / elapsed:F1} 帧/秒，慢帧 {sample.Late}，估计漏帧 {sample.EstimatedMissed}，合并回调 {sample.Merged}，"
            + $"最大值(ms) 提交间隔 {sample.MaxGap:F1}，回调间隔 {sample.MaxCallbackGap:F1}，排队 {sample.MaxQueue:F1}，{stages}，P95/P99 {sample.Percentile(0.95):F1}/{sample.Percentile(0.99):F1}，循环间隔 {sample.MaxLoopGap:F1}";
        _lastVideoReport = now;
        _ = Task.Run(() => LogService.Instance.AddLog(line));
    }

    private void ObserveVideoFrame(long begin, (long QueuedAt, double CallbackGap, int Merged) timing, bool wrapped)
    {
        if (_sample is not { } sample) return;
        var now = Stopwatch.GetTimestamp();
        sample.Record(now, _sourceFps, wrapped, Stopwatch.GetElapsedTime(timing.QueuedAt, begin).TotalMilliseconds,
            Stopwatch.GetElapsedTime(begin, now).TotalMilliseconds, _skipResumeGap ? 0 : timing.CallbackGap, timing.Merged);
        _skipResumeGap = false;
        EvaluateVideoSample(sample, now);
    }

    private void EvaluateVideoSample(HomeVideoMetrics sample, long now)
    {
        var elapsed = Stopwatch.GetElapsedTime(sample.Start, now).TotalSeconds;
        if (elapsed < (_warmingUp ? 5 : 3)) return;
        var adjust = !_warmingUp && VideoMode == HomeVideoMode.Auto
            && _videoPolicy.Observe(_sourceFps, sample.Count / elapsed, (double)sample.Late / sample.Count);
        var reason = _warmingUp ? "预热后" : adjust ? "自适应调整前" : sample.Late > 0 || sample.MaxGap >= 80 ? "慢帧检测"
            : sample.MaxLoopGap > 0 ? "循环检测" : Stopwatch.GetElapsedTime(_lastVideoReport, now).TotalSeconds >= 30 ? "播放抽样" : null;
        if (reason != null) ReportVideoSample(reason, now);
        if (adjust) ConfigureVideoOutput(force: true);
        ResetVideoSample(warmup: false, start: now);
    }

    private void PresentCurrentHomeVideoFrame()
    {
        if (_videoFrameRenderer is null || _activeVideoSlot < 0) return;
        if (_transitionOldSlot >= 0)
            _videoFrameRenderer.RenderTransition(
                _transitionOldSlot, _activeVideoSlot, _videoTransitionProgress);
        else if (_videoLoopTransitionTimer is not null)
            _videoFrameRenderer.RenderLoopTransition(_activeVideoSlot, _videoLoopTransitionProgress);
        else
            _videoFrameRenderer.RenderSingle(_activeVideoSlot);
    }

    private void BeginLoopFrameTransition()
    {
        _videoLoopTransitionTimer?.Stop();
        _videoLoopTransitionProgress = 0;
        _videoLoopTransitionStartedAt = DateTimeOffset.UtcNow;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        _videoLoopTransitionTimer = timer;
        timer.Tick += (_, _) =>
        {
            if (!ReferenceEquals(_videoLoopTransitionTimer, timer)) return;
            var elapsed = (DateTimeOffset.UtcNow - _videoLoopTransitionStartedAt).TotalMilliseconds;
            _videoLoopTransitionProgress = SmoothStep((float)(elapsed / 300d));
            PresentCurrentHomeVideoFrame();
            if (_videoLoopTransitionProgress < 1) return;
            timer.Stop();
            _videoLoopTransitionTimer = null;
            _videoLoopTransitionProgress = 0;
            PresentCurrentHomeVideoFrame();
        };
        timer.Start();
    }

    private static float SmoothStep(float value)
    {
        value = Math.Clamp(value, 0f, 1f);
        return value * value * (3f - 2f * value);
    }

    private void OnHomeVideoOpened(MediaPlayer player, int slot, int request)
    {
        if (_closingHomeMedia || _pendingVideoSlot != slot || request != _videoRequest
            || !ReferenceEquals(_videoPlayers[slot], player)) return;
        _videoReady[slot] = true;
        if (_loopStandby) return;
        LogService.Instance.AddLog($"[首页背景] 动画已打开：请求={request}");
        if (_homeMediaSuspendedForTray) return;
        _pendingVideoTimer?.Stop();
        var readiness = _pendingVideoReadiness ??= new HomeVideoReadinessGate();
        readiness.Start(DateTimeOffset.UtcNow);
        // MediaOpened 只说明媒体已解析。轮询真实播放进度和自然尺寸，让视频表面先在
        // 旧动画/海报下方完成首帧解码与 UniformToFill 布局，再进行可见切换。
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
        _pendingVideoTimer = timer;
        timer.Tick += (_, _) =>
        {
            if (_closingHomeMedia || request != _videoRequest || _pendingVideoSlot != slot
                || !ReferenceEquals(_videoPlayers[slot], player))
            {
                timer.Stop();
                if (ReferenceEquals(_pendingVideoTimer, timer)) _pendingVideoTimer = null;
                return;
            }
            var session = player.PlaybackSession;
            var status = readiness.Observe(
                DateTimeOffset.UtcNow,
                session.PlaybackState == MediaPlaybackState.Playing,
                session.Position,
                session.NaturalVideoWidth,
                session.NaturalVideoHeight,
                _videoFrameReady[slot]);
            if (status == HomeVideoReadinessStatus.Waiting) return;
            timer.Stop();
            if (ReferenceEquals(_pendingVideoTimer, timer)) _pendingVideoTimer = null;
            if (status == HomeVideoReadinessStatus.Ready)
                ActivatePendingVideo(slot, request);
            else
                OnHomeVideoFailed(player, slot, request, "首帧在限定时间内未稳定，已使用静态背景。");
        };
        timer.Start();
    }

    private void ActivatePendingVideo(int slot, int request)
    {
        if (_pendingVideoSlot != slot || request != _videoRequest) return;
        var oldSlot = _activeVideoSlot;
        ReportVideoSample("切换前", Stopwatch.GetTimestamp());
        _activeRequest = request;
        _loopAttempted = false;
        _activeDuration = _videoSources[slot].EndsWith(".mp4", StringComparison.OrdinalIgnoreCase)
            ? _videoPlayers[slot]!.PlaybackSession.NaturalDuration : TimeSpan.Zero;
        _pendingVideoSlot = -1;
        _pendingVideoReadiness = null;
        _activeVideoSlot = slot;
        HomeBackdropImage.Visibility = Visibility.Collapsed;
        HideHomeVideoCover();
        if (_swapVideo != null) HomeVideoSwapHost.Visibility = Visibility.Visible;
        else HomeBackdropVideoFrame.Visibility = Visibility.Visible;
        _videoPolicy = new();
        _limitVideoSurface = false;
        // WebM 在部分系统上会被轨道 API 报成半帧率，未核实前不据此降级。
        _sourceFps = _videoSources[slot].EndsWith(".webm", StringComparison.OrdinalIgnoreCase)
            ? _webmRates[slot] : ReadVideoRate(_videoPlayers[slot]!);
        ConfigureVideoOutput(force: true);
        ResetVideoSample(warmup: true);
        if (_swapVideo is { } swap)
        {
            swap.Activate(slot, request, false);
            if (oldSlot >= 0)
            {
                _videoPlayers[oldSlot]?.Pause();
                _transitionOldSlot = oldSlot;
                var cleanup = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(700) };
                _videoTransitionCleanupTimer = cleanup;
                cleanup.Tick += (_, _) =>
                {
                    cleanup.Stop();
                    if (ReferenceEquals(_videoTransitionCleanupTimer, cleanup)) FinishVideoTransition();
                };
                cleanup.Start();
            }
            LogService.Instance.AddLog($"[首页背景] SwapChain 动画已显示：请求={request}");
            return;
        }
        if (oldSlot < 0)
        {
            _videoFrameRenderer?.RenderSingle(slot);
            LogService.Instance.AddLog($"[首页背景] 动画已显示：请求={request}");
            return;
        }

        // 两路解码帧都已进入 Win2D 纹理。界面始终只显示同一个 ImageSource，
        // 切换只在固定输出纹理内混合，不再交接两个原生视频表面。
        _videoLoopTransitionTimer?.Stop();
        _videoLoopTransitionTimer = null;
        _videoPlayers[oldSlot]?.Pause();
        _transitionOldSlot = oldSlot;
        _videoTransitionProgress = 0;
        _videoTransitionStartedAt = DateTimeOffset.UtcNow;
        var transitionTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        _videoTransitionTimer = transitionTimer;
        transitionTimer.Tick += (_, _) =>
        {
            if (!ReferenceEquals(_videoTransitionTimer, transitionTimer)) return;
            var elapsed = (DateTimeOffset.UtcNow - _videoTransitionStartedAt).TotalMilliseconds;
            _videoTransitionProgress = SmoothStep((float)(elapsed / 500d));
            PresentCurrentHomeVideoFrame();
            if (_videoTransitionProgress < 1) return;
            transitionTimer.Stop();
            _videoTransitionTimer = null;
            // 让最后一帧先提交到固定输出纹理，再释放旧解码器。
            var cleanupTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(200),
            };
            _videoTransitionCleanupTimer = cleanupTimer;
            cleanupTimer.Tick += (_, _) =>
            {
                cleanupTimer.Stop();
                if (!ReferenceEquals(_videoTransitionCleanupTimer, cleanupTimer)) return;
                _videoTransitionCleanupTimer = null;
                FinishVideoTransition();
            };
            cleanupTimer.Start();
        };
        PresentCurrentHomeVideoFrame();
        transitionTimer.Start();
        LogService.Instance.AddLog($"[首页背景] 动画已显示：请求={request}");
    }

    private void OnHomeVideoFailed(MediaPlayer player, int slot, int request, string message)
    {
        if (_closingHomeMedia || (slot != _activeVideoSlot && request != _videoRequest)
            || !ReferenceEquals(_videoPlayers[slot], player)) return;
        var isPending = _pendingVideoSlot == slot;
        var isActive = _activeVideoSlot == slot;
        if (!isPending && !isActive) return;
        if (isPending && _loopStandby)
        {
            CancelPendingVideo();
            LogService.Instance.AddLog($"[首页背景] 循环预读失败，保留播放列表循环：{message}");
            return;
        }
        var source = _videoSources[slot];
        if (!UseOriginalHomeVideoForDiagnostics && source.EndsWith(".webm", StringComparison.OrdinalIgnoreCase)
            && HomeVideoOptimizationService.IsEligible(source) && _needsCompatibility.Add(source))
        {
            var key = _videoKeys[slot];
            LogService.Instance.AddLog($"[首页背景] WebM 无法播放，尝试兼容副本：{message}");
            if (isActive) StopHomeBackdropVideo();
            PrepareCompatibleVideoAsync(source, key);
            return;
        }
        var sameGame = isPending && _activeVideoSlot >= 0
            && _videoKeys[_activeVideoSlot] == _videoKeys[slot];
        if (isPending) CancelPendingVideo();
        if (sameGame && _activeVideoSlot >= 0 && !_homeMediaSuspendedForTray)
        {
            _videoPlayers[_activeVideoSlot]?.Play();
        }
        else
        {
            // 新动画在 MediaOpened/展示之后仍可能因编码不兼容而失败；无论失败发生在
            // 预热还是已显示阶段，都不能把黑色视频表面永久留在窗口上。
            StopHomeBackdropVideo(cancelOptimization: false);
            ShowHomeBackdropImage(_homeBackdropState.Background);
            HomeBackdropBlack.Visibility = HomeBackdropImage.Visibility == Visibility.Visible
                ? Visibility.Visible : Visibility.Collapsed;
            ApplyAppearance();
        }
        LogService.Instance.AddLog($"[首页背景] 动画播放失败，已使用可用背景：{message}");
    }

    private void FinishVideoTransition()
    {
        _videoTransitionCleanupTimer?.Stop();
        _videoTransitionCleanupTimer = null;
        _videoTransitionTimer?.Stop();
        _videoTransitionTimer = null;
        _videoTransitionProgress = 0;
        if (_transitionOldSlot >= 0)
        {
            DisposeVideoSlot(_transitionOldSlot);
            _transitionOldSlot = -1;
        }
        if (_activeVideoSlot >= 0 && _swapVideo == null)
            _videoFrameRenderer?.RenderSingle(_activeVideoSlot);
    }

    private void CancelPendingVideo()
    {
        ++_videoRequest;
        _loopStandby = _loopPlaying = false;
        _pendingVideoTimer?.Stop();
        _pendingVideoTimer = null;
        _pendingVideoReadiness = null;
        if (_pendingVideoSlot < 0) return;
        DisposeVideoSlot(_pendingVideoSlot);
        _pendingVideoSlot = -1;
    }

    private void DisposeVideoSlot(int slot)
    {
        if (slot == _activeVideoSlot)
        {
            ReportVideoSample("停止前", Stopwatch.GetTimestamp());
            _sample = null;
        }
        _rateProbes[slot]?.Cancel();
        _rateProbes[slot]?.Dispose();
        _rateProbes[slot] = null;
        _webmRates[slot] = 0;
        var player = _videoPlayers[slot];
        _videoPlayers[slot] = null;
        _videoKeys[slot] = "";
        _videoSources[slot] = "";
        _videoReady[slot] = false;
        _videoFrameReady[slot] = false;
        _videoLastFramePositions[slot] = TimeSpan.Zero;
        if (_swapVideo is { } swap)
        {
            swap.Retire(slot, () => ReleaseVideoPlayer(player));
            return;
        }
        _videoFrameRenderer?.ClearSlot(slot);
        ReleaseVideoPlayer(player);
    }

    private static void ReleaseVideoPlayer(MediaPlayer? player)
    {
        if (player is null) return;
        try { player.Source = null; }
        catch (Exception ex) { LogService.Instance.AddLog($"[首页背景] 清空视频源失败：{ex.Message}"); }
        try { player.Dispose(); }
        catch (Exception ex) { LogService.Instance.AddLog($"[首页背景] 释放播放器失败：{ex.Message}"); }
    }

    private static bool TryResolveMediaUri(string? source, out Uri uri)
    {
        uri = null!;
        if (string.IsNullOrWhiteSpace(source)) return false;
        if (Path.IsPathFullyQualified(source))
        {
            if (!File.Exists(source)) return false;
            uri = new Uri(source, UriKind.Absolute);
            return true;
        }
        if (!Uri.TryCreate(source, UriKind.Absolute, out var parsed)) return false;
        if (parsed.IsFile && !File.Exists(parsed.LocalPath)) return false;
        if (!parsed.IsFile && !parsed.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) return false;
        uri = parsed;
        return true;
    }

    private static bool IsMediaFile(string? source, params string[] extensions)
    {
        if (string.IsNullOrWhiteSpace(source)) return false;
        var path = Uri.TryCreate(source, UriKind.Absolute, out var uri) && uri.IsFile
            ? uri.LocalPath : source;
        return extensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);
    }

    private void StopHomeBackdropVideo(bool cancelOptimization = true, bool hideCover = true)
    {
        if (cancelOptimization)
        {
            _videoOptimizationCancellation?.Cancel();
            _videoOptimizationCancellation?.Dispose();
            _videoOptimizationCancellation = null;
            _optimizingSource = "";
            _optimizingKey = "";
        }
        CancelPendingVideo();
        FinishVideoTransition();
        if (_activeVideoSlot >= 0)
        {
            DisposeVideoSlot(_activeVideoSlot);
            _activeVideoSlot = -1;
        }
        _videoLoopTransitionTimer?.Stop();
        _videoLoopTransitionTimer = null;
        _videoLoopTransitionProgress = 0;
        _videoControl.Stop();
        HomeVideoSwapHost.Visibility = Visibility.Collapsed;
        HomeBackdropVideoFrame.Visibility = Visibility.Collapsed;
        if (_swapVideo != null) _swapVideo.ClearHold();
        else _videoFrameRenderer?.ClearOutput();
        if (hideCover) HideHomeVideoCover();
    }

    private void StopHomeBackdrop()
    {
        StopHomeBackdropVideo();
        HomeBackdropImage.Source = null;
        HomeBackdropImage.Visibility = Visibility.Collapsed;
        HomeBackdropBlack.Visibility = Visibility.Collapsed;
    }

    private void PrepareHomeMediaForClose()
    {
        if (_closingHomeMedia) return;
        _closingHomeMedia = true;
        _trayResumeTimer?.Stop();
        _trayResumeTimer = null;
        ++_backgroundRequest;
        _homeBackdrop.Changed -= ApplyHomeBackdrop;
        try { StopHomeBackdrop(); }
        catch (Exception ex)
        {
            LogService.Instance.AddLog($"[首页背景] 关闭背景失败：{ex.Message}");
        }
        DetachSwap();
        _videoFrameRenderer?.Dispose();
        _videoFrameRenderer = null;
        HomeBackdropVideoFrame.Source = null;
        // StopHomeBackdrop 已在 XAML 树销毁前释放两个解码器与固定输出纹理。
    }

    private void SuspendHomeMediaForTray()
    {
        _trayResumeTimer?.Stop();
        _trayResumeTimer = null;
        if (_homeMediaSuspendedForTray || _closingHomeMedia) return;
        _homeMediaSuspendedForTray = true;
        _videoControl.Stop();
        _swapVideo?.Pause(true);
        if (_loopStandby)
        {
            CancelPendingVideo();
            _loopAttempted = false;
        }
        ReportVideoSample("托盘暂停前", Stopwatch.GetTimestamp());
        _sample = null;
        _skipResumeGap = true;
        _pendingVideoTimer?.Stop();
        _pendingVideoTimer = null;
        // 隐藏期间持续播放可能使视频表面与解码时钟失去同步。
        // 保留播放器及当前位置，仅暂停解码，恢复时不用重新打开媒体源。
        try
        {
            FinishVideoTransition();
            if (_activeVideoSlot >= 0) _videoPlayers[_activeVideoSlot]?.Pause();
            if (_pendingVideoSlot >= 0) _videoPlayers[_pendingVideoSlot]?.Pause();
        }
        catch (Exception ex) { LogService.Instance.AddLog($"[首页背景] 托盘暂停动画失败：{ex.Message}"); }
    }

    private void ResumeHomeMediaFromTray()
    {
        if (!_homeMediaSuspendedForTray || _closingHomeMedia) return;
        _trayResumeTimer?.Stop();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        _trayResumeTimer = timer;
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            if (!ReferenceEquals(_trayResumeTimer, timer)) return;
            _trayResumeTimer = null;
            if (_closingHomeMedia) return;
            _homeMediaSuspendedForTray = false;
            _swapVideo?.Pause(false);
            if (_swapVideo != null && (_activeVideoSlot >= 0 || _pendingVideoSlot >= 0)) _videoControl.Start();
            if (_activeVideoSlot >= 0) ResetVideoSample(warmup: true);
            try
            {
                if (_activeVideoSlot >= 0)
                    _videoPlayers[_activeVideoSlot]?.Play();
                if (_pendingVideoSlot >= 0)
                    _videoPlayers[_pendingVideoSlot]?.Play();
            }
            catch (Exception ex) { LogService.Instance.AddLog($"[首页背景] 托盘恢复动画失败：{ex.Message}"); }
            if (_pendingVideoSlot >= 0 && _videoReady[_pendingVideoSlot]
                && _videoPlayers[_pendingVideoSlot] is { } pending)
                OnHomeVideoOpened(pending, _pendingVideoSlot, _videoRequest);
        };
        timer.Start();
    }
}
