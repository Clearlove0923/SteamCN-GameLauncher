using SteamCNGameLauncher.Models;
using SteamCNGameLauncher.Models.Home;

namespace SteamCNGameLauncher.Services.Windowing;

/// <summary>布局结果使用 DIP。页面可用宽度已经扣除导航，根尺寸包含导航。</summary>
public readonly record struct HomeLayoutMetrics(
    double Scale, bool Compact, bool FoldNews, double NewsWidth, double NewsHeight,
    double NewsLeft, double NewsBottom, double LaunchRight, double LaunchBottom)
{
    public static HomeLayoutMetrics Calculate(HomeLayoutProfile p, double rootWidth, double rootHeight,
        double dpi, double pageWidth, double pageHeight)
    {
        // 默认 4K 外窗保留原有截图像素布局，允许系统边框占用少量客户区。
        bool original = Math.Abs(rootWidth * dpi - LauncherDimensions.WindowWidth) <= 32 &&
                        Math.Abs(rootHeight * dpi - LauncherDimensions.WindowHeight) <= 32;
        double s = original ? 1 / dpi : Math.Min(rootWidth / LauncherDimensions.WindowWidth,
                                                  rootHeight / LauncherDimensions.WindowHeight);
        double dock = (2 * p.StartButtonWidth + p.LaunchMenuButtonWidth + 12) * s + 12;
        double required = (p.NewsLeft + p.NewsWidth + p.LaunchRight) * s + dock + 16;
        if ((original || rootWidth * dpi > LauncherDimensions.WindowWidth || s >= 0.8) && required <= pageWidth &&
            (p.NewsHeight + p.NewsBottom) * s + 48 <= pageHeight)
            return new(s, false, false, p.NewsWidth * s, p.NewsHeight * s,
                p.NewsLeft * s, p.NewsBottom * s, p.LaunchRight * s, p.LaunchBottom * s);

        // 紧凑布局保留原生字号和点击区域，宽度不足时在启动栏上方展开资讯。
        bool fold = pageWidth < 720 || pageHeight < 360;
        double edge = fold ? 8 : 16;
        double bottom = fold ? 60 : edge;
        double width = Math.Max(1, Math.Min(400, pageWidth - (fold ? 16 : 348)));
        double height = Math.Max(1, Math.Min(320, pageHeight - 48 - bottom));
        return new(s, true, fold, width, height, edge, bottom, edge, edge);
    }
}
