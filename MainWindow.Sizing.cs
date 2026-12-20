using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using SteamCNGameLauncher.Models;
using SteamCNGameLauncher.Services;
using SteamCNGameLauncher.Services.Windowing;
using Windows.Graphics;

namespace SteamCNGameLauncher;

public sealed partial class MainWindow
{
    private readonly DispatcherTimer _sizingTimer = new() { Interval = TimeSpan.FromMilliseconds(150) };
    private bool _initialPlacement = true;
    private bool _movingWindow;
    private bool _sizingClosed;
    private BoundsPx? _lastAttempt;
    private SubclassProc? _windowProc;

    private void InitializeWindowSizing(nint hwnd, AppWindow app)
    {
        ApplyWindowBounds();
        _windowProc = ObserveWindowMessage;
        if (!SetWindowSubclass(hwnd, _windowProc, 1, 0))
        {
            _windowProc = null;
            LogService.Instance.AddLog("[窗口] 未能监听移动结束，改用延时检查。");
        }

        _sizingTimer.Tick += (_, _) =>
        {
            _sizingTimer.Stop();
            if (!_sizingClosed && !_movingWindow && app.IsVisible) ApplyWindowBounds();
        };
        app.Changed += OnAppWindowChanged;
        Activated += OnSizingActivated;
        _appearance.WindowScaleChanged += ScheduleSizing;
        WindowRoot.Loaded += OnSizingLoaded;
        WindowRoot.SizeChanged += (_, _) => UpdateShellLayout();
        Closed += (_, _) =>
        {
            _sizingClosed = true;
            _sizingTimer.Stop();
            app.Changed -= OnAppWindowChanged;
            Activated -= OnSizingActivated;
            _appearance.WindowScaleChanged -= ScheduleSizing;
            WindowRoot.Loaded -= OnSizingLoaded;
            if (WindowRoot.XamlRoot is { } root) root.Changed -= OnRootChanged;
            if (_windowProc != null) RemoveWindowSubclass(hwnd, _windowProc, 1);
        };
    }

    private void OnSizingLoaded(object sender, RoutedEventArgs args)
    {
        WindowRoot.Loaded -= OnSizingLoaded;
        WindowRoot.XamlRoot.Changed += OnRootChanged;
        UpdateShellLayout();
        ScheduleSizing();
    }

    private void OnRootChanged(XamlRoot sender, XamlRootChangedEventArgs args)
    {
        UpdateShellLayout();
        ScheduleSizing();
    }

    private void UpdateShellLayout()
    {
        var root = WindowRoot.XamlRoot;
        if (root is null || WindowRoot.ActualWidth <= 0) return;
        double rail = WindowRoot.ActualWidth < 720 ? 48 : LauncherDimensions.SidebarWidth;
        NavView.CompactPaneLength = SidebarBackdrop.Width = rail;
        // 与侧栏重叠一个逻辑像素，鼠标横移时不经过无命中间隙。
        GameLibraryOverlay.Margin = new Thickness(rail - 1, 12, 0, 0);
        GameLibraryOverlay.MaxWidth = Math.Clamp(WindowRoot.ActualWidth - rail - 8, 1, 1600);
        var inset = (_appWindow?.TitleBar.RightInset ?? 0) / root.RasterizationScale;
        TitleDragRegion.Margin = new Thickness(rail, 0, Math.Max(150, inset), 0);
    }

    private void OnSizingActivated(object sender, WindowActivatedEventArgs args)
    {
        if (args.WindowActivationState != WindowActivationState.Deactivated) ScheduleSizing();
    }

    private void OnAppWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (args.DidPositionChange || args.DidSizeChange || args.DidPresenterChange)
            ScheduleSizing();
    }

    private void ScheduleSizing()
    {
        if (_sizingClosed || _movingWindow) return;
        _sizingTimer.Stop();
        _sizingTimer.Start();
    }

    private void ApplyWindowBounds()
    {
        if (_appWindow is not { } app || _sizingClosed || _movingWindow) return;
        try
        {
            if (app.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized }) return;
            var area = DisplayArea.GetFromWindowId(app.Id, DisplayAreaFallback.Nearest);
            if (area is null) return;

            // WorkArea 和双参数 MoveAndResize 均使用显示器内坐标，Position 使用桌面坐标。
            var outer = area.OuterBounds;
            var work = area.WorkArea;
            var pos = app.Position;
            var size = app.Size;
            var current = new BoundsPx(pos.X - outer.X, pos.Y - outer.Y, size.Width, size.Height);
            var next = LauncherWindowPolicy.Calculate(outer.Width, outer.Height,
                new BoundsPx(work.X, work.Y, work.Width, work.Height),
                _appearance.Settings.WindowScalePercent, _initialPlacement ? null : current);
            if (next is not { } r) return;
            if (current == r)
            {
                _initialPlacement = false;
                _lastAttempt = null;
                return;
            }

            // 系统可能调整请求的尺寸；避免 Changed 引发相同请求循环。
            var target = r with { X = r.X + outer.X, Y = r.Y + outer.Y };
            if (_lastAttempt == target) return;
            _lastAttempt = target;
            app.MoveAndResize(new RectInt32(r.X, r.Y, r.Width, r.Height), area);
            _initialPlacement = false;
            LogService.Instance.AddLog($"[窗口] 屏幕 {outer.Width}×{outer.Height}，工作区 {work.Width}×{work.Height}，窗口 {r.Width}×{r.Height}");
        }
        catch (COMException ex)
        {
            _lastAttempt = null;
            LogService.Instance.AddLog($"[窗口] 显示区域暂不可用：{ex.Message}");
        }
    }

    // 在系统移动循环中不能主动校正位置，否则窗口会在跨屏途中被拉回。
    private nint ObserveWindowMessage(nint hwnd, uint msg, nuint wParam, nint lParam, nuint id, nuint data)
    {
        switch (msg)
        {
            case 0x0231: // WM_ENTERSIZEMOVE
                _movingWindow = true;
                _sizingTimer.Stop();
                break;
            case 0x0232: // WM_EXITSIZEMOVE
                _movingWindow = false;
                _lastAttempt = null;
                ScheduleSizing();
                break;
            case 0x001A: // WM_SETTINGCHANGE（含任务栏工作区）
            case 0x007E: // WM_DISPLAYCHANGE
            case 0x02E0: // WM_DPICHANGED
                _lastAttempt = null;
                ScheduleSizing();
                break;
            case 0x0082: // WM_NCDESTROY
                if (_windowProc != null) RemoveWindowSubclass(hwnd, _windowProc, id);
                break;
        }
        return DefSubclassProc(hwnd, msg, wParam, lParam);
    }

    private delegate nint SubclassProc(nint hwnd, uint msg, nuint wParam, nint lParam, nuint id, nuint data);

    [DllImport("comctl32.dll")]
    private static extern bool SetWindowSubclass(nint hwnd, SubclassProc callback, nuint id, nuint data);
    [DllImport("comctl32.dll")]
    private static extern bool RemoveWindowSubclass(nint hwnd, SubclassProc callback, nuint id);
    [DllImport("comctl32.dll")]
    private static extern nint DefSubclassProc(nint hwnd, uint msg, nuint wParam, nint lParam);
}
