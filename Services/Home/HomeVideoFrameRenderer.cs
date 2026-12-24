using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;
using Windows.Media.Playback;

namespace SteamCNGameLauncher.Services.Home;

/// <summary>
/// Owns the single, stable XAML output surface used by every home video. MediaPlayer
/// instances only decode frames; changing games or looping never replaces the visual.
/// </summary>
public sealed class HomeVideoFrameRenderer : IDisposable
{
    private int OutputWidth => _format.Width;
    private int OutputHeight => _format.Height;
    private VideoOutput _format;
    internal VideoOutput Format => _format;
    private readonly Image? _target;
    private readonly CanvasSwapChain? _chain;
    internal long BeforePresent { get; private set; }

    internal HomeVideoFrameRenderer(CanvasSwapChain chain)
    {
        _chain = chain;
        _device = chain.Device;
        _format = new(1, 1, false);
    }

    private CanvasDrawingSession BeginDraw() => _chain != null
        ? _chain.CreateDrawingSession(Colors.Black)
        : _output!.CreateDrawingSession(Colors.Black);
    private bool _publishPending = true;

    private readonly CanvasDevice _device;
    private CanvasImageSource? _output;
    private readonly CanvasRenderTarget?[] _frames = new CanvasRenderTarget?[2];
    private readonly uint[] _frameWidths = new uint[2];
    private readonly uint[] _frameHeights = new uint[2];
    private CanvasRenderTarget? _loopHold;
    private bool _disposed;

    public HomeVideoFrameRenderer(Image target)
    {
        _device = CanvasDevice.GetSharedDevice();
        _target = target;
        _format = new(1, 1, false);
        _output = new CanvasImageSource(_device, 1, 1, 96);
    }

    internal void Configure(VideoOutput format)
    {
        if (_disposed || format == _format || format.Width < 1 || format.Height < 1) return;
        // 新画布画好首帧后再交给 XAML，避免 DPI 变化时露出空白。
        if (format.Width != OutputWidth || format.Height != OutputHeight)
        {
            if (_chain != null) _chain.ResizeBuffers(format.Width, format.Height);
            else _output = new CanvasImageSource(_device, format.Width, format.Height, 96);
            _publishPending = true;
        }
        _format = format;
    }

    private void Publish()
    {
        if (_chain != null)
        {
            BeforePresent = System.Diagnostics.Stopwatch.GetTimestamp();
            _chain.Present(1);
            return;
        }
        if (!_publishPending) return;
        _target!.Source = _output;
        _publishPending = false;
    }

    public bool CopyFrame(MediaPlayer player, int slot, uint width, uint height)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if ((uint)slot >= _frames.Length || width == 0 || height == 0) return false;

        if (_frames[slot] is null || _frameWidths[slot] != width || _frameHeights[slot] != height)
        {
            _frames[slot]?.Dispose();
            _frames[slot] = new CanvasRenderTarget(_device, width, height, 96);
            _frameWidths[slot] = width;
            _frameHeights[slot] = height;
        }

        player.CopyFrameToVideoSurface(_frames[slot]);
        return true;
    }

    public void RenderSingle(int slot)
    {
        if (_disposed) return;
        using (var drawing = BeginDraw())
            DrawCover(drawing, _frames.ElementAtOrDefault(slot), 1f);
        Publish();
    }

    public void RenderTransition(int oldSlot, int newSlot, float progress)
    {
        if (_disposed) return;
        progress = Math.Clamp(progress, 0f, 1f);
        using (var drawing = BeginDraw())
        {
            DrawCover(drawing, _frames.ElementAtOrDefault(newSlot), 1f);
            DrawCover(drawing, _frames.ElementAtOrDefault(oldSlot), 1f - progress);
        }
        Publish();
    }

    // 保留最后一帧的所有权，避免为了循环渐变额外缩放并复制整张纹理。
    internal void TakeLoopHold(int slot)
    {
        (_loopHold, _frames[slot]) = (_frames[slot], _loopHold);
        _frameWidths[slot] = _frames[slot]?.SizeInPixels.Width ?? 0;
        _frameHeights[slot] = _frames[slot]?.SizeInPixels.Height ?? 0;
    }

    internal void ClearLoopHold()
    {
        _loopHold?.Dispose();
        _loopHold = null;
    }

    public bool CaptureLoopHold(int slot)
    {
        if (_disposed || _frames.ElementAtOrDefault(slot) is null) return false;
        if (_loopHold?.SizeInPixels.Width != OutputWidth || _loopHold.SizeInPixels.Height != OutputHeight)
        {
            _loopHold?.Dispose();
            _loopHold = new CanvasRenderTarget(_device, OutputWidth, OutputHeight, 96);
        }
        using var drawing = _loopHold.CreateDrawingSession();
        drawing.Clear(Colors.Black);
        DrawCover(drawing, _frames[slot], 1f);
        return true;
    }

    public void RenderLoopTransition(int slot, float progress)
    {
        if (_disposed) return;
        progress = Math.Clamp(progress, 0f, 1f);
        using (var drawing = BeginDraw())
        {
            DrawCover(drawing, _frames.ElementAtOrDefault(slot), 1f);
            DrawCover(drawing, _loopHold, 1f - progress);
        }
        Publish();
    }

    public void ClearSlot(int slot)
    {
        if ((uint)slot >= _frames.Length) return;
        _frames[slot]?.Dispose();
        _frames[slot] = null;
        _frameWidths[slot] = 0;
        _frameHeights[slot] = 0;
    }

    public void ClearOutput()
    {
        if (_disposed) return;
        using var drawing = BeginDraw();
    }

    private void DrawCover(CanvasDrawingSession drawing, CanvasRenderTarget? frame, float opacity)
    {
        if (frame is null || opacity <= 0) return;
        var sourceWidth = frame.SizeInPixels.Width;
        var sourceHeight = frame.SizeInPixels.Height;
        if (sourceWidth == 0 || sourceHeight == 0) return;

        var outputRatio = (double)OutputWidth / OutputHeight;
        var sourceRatio = (double)sourceWidth / sourceHeight;
        Rect source;
        if (sourceRatio > outputRatio)
        {
            var width = sourceHeight * outputRatio;
            source = new Rect((sourceWidth - width) / 2d, 0, width, sourceHeight);
        }
        else
        {
            var height = sourceWidth / outputRatio;
            source = new Rect(0, (sourceHeight - height) / 2d, sourceWidth, height);
        }

        var interpolation = _format.HighQuality && (source.Width != OutputWidth || source.Height != OutputHeight)
            ? CanvasImageInterpolation.HighQualityCubic : CanvasImageInterpolation.Linear;
        drawing.DrawImage(frame, new Rect(0, 0, OutputWidth, OutputHeight), source, opacity, interpolation);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var frame in _frames) frame?.Dispose();
        _loopHold?.Dispose();
        // CanvasImageSource is managed by XAML and the shared CanvasDevice may be used by
        // other Win2D consumers; only renderer-owned render targets are disposable here.
    }
}
