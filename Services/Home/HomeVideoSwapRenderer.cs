using Microsoft.Graphics.Canvas;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Numerics;
using System.Threading.Channels;
using Windows.Media.Playback;

namespace SteamCNGameLauncher.Services.Home;

internal readonly record struct VideoSubmission(int Request, long Timestamp, TimeSpan Position,
    bool Wrapped, double Queue, double Copy, double Draw, double Present, double Callback, int Merged);

// The UI owns the panel and playback decisions. All operations on the attached buffers,
// including retirement of their media sources, run in order on this single consumer.
internal sealed class HomeVideoSwapRenderer : IDisposable
{
    private readonly BlockingCollection<Action> _work = new();
    private readonly CanvasSwapChain _chain;
    private readonly Action<Exception> _failed;
    private readonly Action<MediaPlayer, int, bool> _ready;
    private readonly MediaPlayer?[] _players = new MediaPlayer?[2];
    private readonly TimeSpan[] _positions = new TimeSpan[2];
    private readonly bool[] _notified = new bool[2];
    private readonly Channel<VideoSubmission> _reports = Channel.CreateBounded<VideoSubmission>(
        new BoundedChannelOptions(256) { SingleReader = true, SingleWriter = true,
            FullMode = BoundedChannelFullMode.DropOldest });
    private HomeVideoFrameRenderer _renderer = null!;
    private int _active = -1, _previous = -1, _armed = -1;
    private long _transition;
    private bool _loop, _paused;
    private int _request, _standby = -1, _loopReady = -1;
    private VideoSubmission _firstLoopFrame;
    private volatile bool _faulted;
    internal ChannelReader<VideoSubmission> Reports => _reports.Reader;

    internal HomeVideoSwapRenderer(CanvasSwapChain chain, Action<Exception> failed,
        Action<MediaPlayer, int, bool> ready)
    {
        _chain = chain;
        _failed = failed;
        _ready = ready;
        _work.Add(() => _renderer = new HomeVideoFrameRenderer(chain));
        new Thread(Run) { IsBackground = true, Name = "Home video presentation" }.Start();
    }

    private void Run()
    {
        try
        {
            foreach (var work in _work.GetConsumingEnumerable())
            {
                try { work(); }
                catch (Exception ex)
                {
                    if (_faulted) continue;
                    _faulted = true;
                    _failed(ex);
                }
            }
        }
        finally
        {
            _renderer?.Dispose();
            _chain.Dispose();
            _work.Dispose();
        }
    }

    internal void Configure(VideoOutput format, double width, double height) => _work.Add(() =>
    {
        if (_faulted) return;
        _renderer.Configure(format);
        // 96-DPI buffers use physical pixels. Map them back to the panel's logical size.
        _chain.TransformMatrix = Matrix3x2.CreateScale((float)(width / format.Width), (float)(height / format.Height));
    });

    internal void Register(int slot, MediaPlayer player, bool standby) => _work.Add(() =>
    {
        _players[slot] = player;
        if (standby) _standby = slot;
        _notified[slot] = false;
        _positions[slot] = TimeSpan.Zero;
    });

    internal void Pause(bool paused) => _work.Add(() => _paused = paused);
    internal void ArmLoop(int slot) => _work.Add(() =>
    {
        _armed = slot;
        _standby = -1;
    });

    internal void Activate(int slot, int request, bool loop) => _work.Add(() =>
    {
        if (_faulted) return;
        _previous = _active;
        _active = slot;
        _armed = _loopReady = -1;
        _loop = loop;
        _request = request;
        if (loop)
        {
            _renderer.TakeLoopHold(_previous);
            _previous = -1;
        }
        _transition = Stopwatch.GetTimestamp();
        if (_paused) return;
        if (loop) Submit(slot, _firstLoopFrame);
        else Draw(slot);
    });

    internal void ClearHold() => _work.Add(() =>
    {
        if (!_faulted) _renderer.ClearLoopHold();
    });

    internal void Retire(int slot, Action release) => _work.Add(() =>
    {
        _players[slot] = null;
        if (_active == slot) { _active = -1; _loop = false; }
        if (_armed == slot) _armed = -1;
        if (_standby == slot) _standby = -1;
        if (_loopReady == slot) _loopReady = -1;
        if (_previous == slot) _previous = -1;
        try { if (!_faulted) _renderer.ClearSlot(slot); }
        finally { release(); }
    });

    internal bool QueueFrame(Action frame)
    {
        try { return !_faulted && _work.TryAdd(frame); }
        catch (InvalidOperationException) { return false; } // callback concurrent with close
    }

    internal void Copy(MediaPlayer player, int slot, (long QueuedAt, double CallbackGap, int Merged) timing)
    {
        if (_paused || _faulted || !ReferenceEquals(_players[slot], player)
            || slot == _standby || slot == _previous || _renderer.Format.Width <= 1) return;
        var start = Stopwatch.GetTimestamp();
        var session = player.PlaybackSession;
        var position = session.Position;
        var width = session.NaturalVideoWidth;
        var height = session.NaturalVideoHeight;
        if (width == 0 || height == 0) return;
        var wrapped = slot == _active && _positions[slot] >= TimeSpan.FromSeconds(1)
            && position + TimeSpan.FromMilliseconds(500) < _positions[slot];
        if (wrapped)
        {
            _renderer.TakeLoopHold(slot);
            _loop = true;
            _transition = start;
        }
        _positions[slot] = position;
        if (!_renderer.CopyFrame(player, slot, width, height)) return;
        var copied = Stopwatch.GetTimestamp();
        var frame = new VideoSubmission(_request, 0, position, wrapped,
            Stopwatch.GetElapsedTime(timing.QueuedAt, start).TotalMilliseconds,
            Stopwatch.GetElapsedTime(start, copied).TotalMilliseconds, 0, 0, timing.CallbackGap, timing.Merged);
        if (slot != _active)
        {
            // The UI may acknowledge after another frame. Keep timings for the actual texture.
            if (slot == _armed || slot == _loopReady) _firstLoopFrame = frame with { Wrapped = true };
            if (!_notified[slot] || slot == _armed)
            {
                if (_active < 0) _renderer.RenderSingle(slot);
                _notified[slot] = true;
                var loop = slot == _armed;
                if (loop) { _armed = -1; _loopReady = slot; }
                _ready(player, slot, loop);
            }
            return;
        }

        Submit(slot, frame);
    }

    private void Submit(int slot, VideoSubmission frame)
    {
        var begin = Stopwatch.GetTimestamp();
        Draw(slot);
        var end = Stopwatch.GetTimestamp();
        var submitted = _renderer.BeforePresent;
        _reports.Writer.TryWrite(frame with
        {
            Timestamp = end,
            Draw = Stopwatch.GetElapsedTime(begin, submitted).TotalMilliseconds,
            Present = Stopwatch.GetElapsedTime(submitted, end).TotalMilliseconds
        });
    }

    private void Draw(int slot)
    {
        var progress = (float)(Stopwatch.GetElapsedTime(_transition).TotalMilliseconds / (_loop ? 300 : 500));
        if (progress >= 1) { _loop = false; _previous = -1; }
        if (!_loop && _previous < 0) { _renderer.RenderSingle(slot); return; }
        progress = progress * progress * (3 - 2 * progress);
        if (_loop) _renderer.RenderLoopTransition(slot, progress);
        else _renderer.RenderTransition(_previous, slot, progress);
    }

    public void Dispose() => _work.CompleteAdding();
}
