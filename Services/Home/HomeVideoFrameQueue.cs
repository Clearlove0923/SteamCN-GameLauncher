namespace SteamCNGameLauncher.Services.Home;

/// <summary>每个播放器最多等待一次渲染调度。复制开始后，允许下一帧排队。</summary>
internal sealed class HomeVideoFrameQueue
{
    private int _queued;

    private long _lastCallback;
    private long _queuedAt;
    private long _maxInterval;
    private int _merged;

    public bool TryQueue()
    {
        var now = System.Diagnostics.Stopwatch.GetTimestamp();
        var last = Interlocked.Exchange(ref _lastCallback, now);
        if (last > 0 && now - last > Volatile.Read(ref _maxInterval))
            Interlocked.Exchange(ref _maxInterval, now - last);
        if (Interlocked.Exchange(ref _queued, 1) != 0)
        {
            Interlocked.Increment(ref _merged);
            return false;
        }
        _queuedAt = now;
        return true;
    }

    public (long QueuedAt, double CallbackGap, int Merged) BeginCopy()
    {
        var queuedAt = _queuedAt;
        var ticks = Interlocked.Exchange(ref _maxInterval, 0);
        var merged = Interlocked.Exchange(ref _merged, 0);
        Release();
        return (queuedAt, ticks * 1000d / System.Diagnostics.Stopwatch.Frequency, merged);
    }

    public void Release() => Interlocked.Exchange(ref _queued, 0);
}
