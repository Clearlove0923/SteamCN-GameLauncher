using SteamCNGameLauncher.Models;

namespace SteamCNGameLauncher.Services.Home;

internal readonly record struct VideoOutput(int Width, int Height, bool HighQuality);

internal sealed class HomeVideoRenderPolicy
{
    private int _level;
    private int _slow;
    private int _stable;
    private int _maxLevel;

    public VideoOutput Select(double width, double height, double dpiScale, HomeVideoMode mode)
    {
        var limit = mode == HomeVideoMode.Performance ? 1080 : 2160;
        var scale = Math.Min(dpiScale, Math.Min(limit * (16d / 9) / width, limit / height));
        // 宽高同步缩放。小窗口不再降级，大窗口最多降到约 720p。
        _maxLevel = mode == HomeVideoMode.Auto
            ? Math.Clamp((int)Math.Ceiling(Math.Log(height * scale / 720, 4d / 3)), 0, 4)
            : 0;
        _level = Math.Min(_level, _maxLevel);
        scale *= Math.Max(Math.Pow(0.75, _level), Math.Min(1, 720 / (height * scale)));
        return new((int)Math.Round(width * scale), (int)Math.Round(height * scale),
            mode != HomeVideoMode.Performance && _level == 0);
    }

    // 只按媒体自身的帧率评估，不把正常的低帧率动画误判为掉帧。
    public bool Observe(double sourceFps, double submittedFps, double lateFraction)
    {
        if (sourceFps <= 0 || !double.IsFinite(sourceFps)) return false;
        var ratio = submittedFps / sourceFps;
        _slow = ratio < 0.85 || lateFraction > 0.15 ? _slow + 1 : 0;
        _stable = ratio >= 0.96 && lateFraction < 0.03 ? _stable + 1 : 0;
        if (_slow >= 2 && _level < _maxLevel) _level++;
        else if (_stable >= 5 && _level > 0) _level--;
        else return false;
        _slow = _stable = 0;
        return true;
    }
}
