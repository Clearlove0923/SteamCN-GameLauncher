using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI.Xaml;
using SteamCNGameLauncher.Services;
using SteamCNGameLauncher.Services.Home;
using System.Diagnostics;
using Windows.Graphics.DirectX;
using Windows.Media.Playback;

namespace SteamCNGameLauncher;

public sealed partial class MainWindow
{
    private volatile HomeVideoSwapRenderer? _swapVideo;
    private CanvasSwapChainPanel? _swapPanel;
    private readonly DispatcherTimer _videoControl = new() { Interval = TimeSpan.FromMilliseconds(50) };
    private bool _swapDisabled;
    private VideoOutput _swapFormat;
    private (double Width, double Height) _swapViewport;
    private long _videoStageStart;

    private void EnsureVideoRenderer()
    {
        if (_swapDisabled || _swapVideo != null) return;
        CanvasSwapChain? chain = null;
        try
        {
            _swapPanel = new CanvasSwapChainPanel();
            HomeVideoSwapHost.Child = _swapPanel;
            chain = new CanvasSwapChain(CanvasDevice.GetSharedDevice(), 1, 1, 96,
                DirectXPixelFormat.B8G8R8A8UIntNormalized, 2, CanvasAlphaMode.Premultiplied);
            _swapPanel.SwapChain = chain;
            var dispatcher = DispatcherQueue;
            _swapVideo = new HomeVideoSwapRenderer(chain,
                ex => dispatcher.TryEnqueue(() => FallBackToImage(ex)),
                (player, slot, loop) => dispatcher.TryEnqueue(() => SwapFrameReady(player, slot, loop)));
            chain = null; // ownership transferred to the worker
            _videoControl.Tick += PollVideo;
            LogService.Instance.AddLog("[首页背景] 启用 SwapChain 独立渲染线程，双缓冲");
        }
        catch (Exception ex)
        {
            FallBackToImage(ex);
            chain?.Dispose();
        }
    }

    private void DetachSwap()
    {
        _videoControl.Stop();
        _videoControl.Tick -= PollVideo;
        var renderer = _swapVideo;
        _swapVideo = null;
        HomeVideoSwapHost.Visibility = Visibility.Collapsed;
        try { if (_swapPanel != null) _swapPanel.SwapChain = null; }
        catch (Exception ex) { LogService.Instance.AddLog($"[首页背景] 交换链解绑失败：{ex.Message}"); }
        HomeVideoSwapHost.Child = null;
        _swapPanel = null;
        renderer?.Dispose();
    }

    private void FallBackToImage(Exception error)
    {
        if (_closingHomeMedia || _swapDisabled) return;
        _swapDisabled = true;
        LogService.Instance.AddLog($"[首页背景] SwapChain 回退 ImageSource：{error}");
        DetachSwap();
        Array.Clear(_videoFrameReady);
        if (_transitionOldSlot >= 0) FinishVideoTransition();
        ConfigureVideoOutput(true);
        if (_activeVideoSlot >= 0)
        {
            HomeBackdropVideoFrame.Visibility = Visibility.Visible;
            ResetVideoSample(true);
        }
    }

    private void SwapFrameReady(MediaPlayer player, int slot, bool loop)
    {
        if (_closingHomeMedia || _swapVideo == null || _pendingVideoSlot != slot
            || !ReferenceEquals(_videoPlayers[slot], player)) return;
        _videoFrameReady[slot] = true;
        if (!loop && !_loopStandby)
            LogService.Instance.AddLog($"[首页背景] 首帧就绪 {Stopwatch.GetElapsedTime(_videoStageStart).TotalMilliseconds:F1} ms");
        if (!loop || !_loopStandby || !_loopPlaying || _activeVideoSlot < 0 || _homeMediaSuspendedForTray) return;
        var old = _activeVideoSlot;
        _activeVideoSlot = slot;
        _pendingVideoSlot = -1;
        _loopStandby = _loopPlaying = _loopAttempted = false;
        _swapVideo.Activate(slot, _activeRequest, true);
        _videoPlayers[old]?.Pause();
        DisposeVideoSlot(old);
    }

    // Batched telemetry only. The worker keeps presenting while the UI is busy.
    private void PollVideo(object? sender, object e)
    {
        if (_swapVideo is not { } swap || _homeMediaSuspendedForTray || _closingHomeMedia) return;
        ConfigureVideoOutput();
        var slot = _activeVideoSlot;
        TimeSpan? latest = null;
        while (swap.Reports.TryRead(out var frame))
        {
            if (slot < 0 || frame.Request != _activeRequest
                || _sample == null || frame.Timestamp <= _sample.Start) continue;
            latest = frame.Position;
            if (frame.Wrapped)
            {
                if (_loopStandby) CancelPendingVideo();
                _loopAttempted = false;
            }
            _sample.Record(frame.Timestamp, _sourceFps, frame.Wrapped, frame.Queue, frame.Draw,
                _skipResumeGap ? 0 : frame.Callback, frame.Merged, frame.Copy, frame.Present);
            _skipResumeGap = false;
            EvaluateVideoSample(_sample, frame.Timestamp);
        }
        if (latest.HasValue && _activeDuration > TimeSpan.Zero && !_homeBackdropState.IsHolding
            && _transitionOldSlot < 0 && _videoOptimizationCancellation == null)
            PrepareLoopIfNeeded(slot, latest.Value);
    }
}
