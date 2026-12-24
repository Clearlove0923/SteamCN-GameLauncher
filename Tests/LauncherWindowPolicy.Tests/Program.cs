using System.Text.Json;
using SteamCNGameLauncher.Models;
using SteamCNGameLauncher.Services.Home;
using SteamCNGameLauncher.Services.Windowing;
using static SteamCNGameLauncher.Services.Windowing.LauncherWindowPolicy;

static void Check(bool ok, string label)
{
    if (!ok) throw new InvalidOperationException(label);
}

Check(Calculate(1920, 1080, new(0, 0, 1920, 1032)) == new BoundsPx(320, 156, 1280, 720), "bottom");
Check(Calculate(1920, 1080, new(48, 0, 1872, 1080)) == new BoundsPx(344, 180, 1280, 720), "left");
Check(Calculate(1920, 1080, new(0, 48, 1920, 1032)) == new BoundsPx(320, 204, 1280, 720), "top");
Check(Calculate(1920, 1080, default) is null, "display temporarily unavailable");
Check(Calculate(1919, 1080, new(0, 0, 1919, 1080))?.Width == 1120, "threshold");
Check(Calculate(3840, 2160, new(0, 0, 3840, 2088), 120)?.Width == 2304, "120%");
Check(JsonSerializer.Deserialize<AppearanceSettings>("{}")!.WindowScalePercent == 100, "old settings");
var settings = new AppearanceSettings { WindowScalePercent = 90 };
settings.InitializePerPageSettings();
Check(JsonSerializer.Deserialize<AppearanceSettings>(JsonSerializer.Serialize(settings))!.WindowScalePercent == 90,
    "scale is independent of per-page backgrounds");

var profile = new HomeLayoutProfileCatalog().Resolve(null);
var standard = HomeLayoutMetrics.Calculate(profile, 1920, 1080, 1, 1820, 1010);
Check(standard.NewsLeft == 48 && standard.NewsBottom == 76 && standard.NewsWidth == 576
    && standard.LaunchRight == 90, "news moves left without changing dock or size");
var compact = HomeLayoutMetrics.Calculate(profile, 1000, 560, 1, 900, 510);
Check(compact.NewsLeft == 4 && compact.LaunchRight == 16, "compact news keeps navigation clearance");
int count = 0, layouts = 0;
foreach (var (w, h, expected) in new[]
{
    (3840,2160,1920), (3440,1440,1440), (2560,1600,1440), (2560,1440,1440),
    (1920,1200,1280), (1920,1080,1280), (1600,900,1120), (1366,768,960),
    (1280,720,960), (1024,768,912), (1080,1920,960)
})
{
    Check(Calculate(w, h, new(0, 0, w, h - 48))?.Width == expected, $"tier {w}x{h}");
    foreach (var work in new BoundsPx[] { new(0,0,w,h-48), new(0,48,w,h-48), new(48,0,w-48,h), new(0,0,w-48,h) })
    foreach (int percent in new[] { 80, 90, 100, 110, 120, 0, 133 })
    foreach (var current in new BoundsPx?[] { null, new(-400,-500,1920,1080), new(5000,5000,960,540) })
    {
        var b = Calculate(w, h, work, percent, current)!.Value;
        Check(b.Width * 9 == b.Height * 16, "ratio");
        Check(b.Width * 10 <= 9 * work.Width && b.Height * 10 <= 9 * work.Height, "cap");
        Check(b.X >= work.X && b.Y >= work.Y && b.X + b.Width <= work.X + work.Width &&
              b.Y + b.Height <= work.Y + work.Height, "work area");
        Check(Calculate(w, h, work, percent, b) == b, "stable");
        if (percent is 0 or 133) Check(Calculate(w, h, work, 100, current) == b, "invalid scale");
        count++;

        foreach (double dpi in new[] { 1, 1.25, 1.5, 1.75, 2 })
        {
            double rw = (b.Width - 16) / dpi, rh = (b.Height - 16) / dpi;
            double available = rw - (rw < 720 ? 48 : 68);
            var m = HomeLayoutMetrics.Calculate(profile, rw, rh, dpi, available, rh);
            Check(m.NewsHeight > 0 && m.NewsHeight + m.NewsBottom <= rh - 48, "title clearance");
            if (b.Width == 1920)
                Check(!m.Compact && Math.Abs(m.NewsWidth * dpi - 576) < 0.01 &&
                      Math.Abs(m.LaunchRight * dpi - 90) < 0.01, "4K original layout");
            if (m.FoldNews)
                Check(m.NewsBottom >= 44 + m.LaunchBottom && available >= 296, "folded dock");
            else
            {
                double dock = m.Compact ? 300 : (2 * profile.StartButtonWidth +
                    profile.LaunchMenuButtonWidth + 12) * m.Scale + 12;
                Check(m.NewsWidth + m.NewsLeft + m.LaunchRight + dock + 16 <= available, "no overlap");
            }
            layouts++;
        }
    }
}
Console.WriteLine($"Passed {count} window cases and {layouts} home layouts.");
