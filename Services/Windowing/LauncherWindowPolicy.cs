using System;

namespace SteamCNGameLauncher.Services.Windowing;

public readonly record struct BoundsPx(int X, int Y, int Width, int Height);

public static class LauncherWindowPolicy
{
    public static int NormalizePercent(int value) =>
        value is 80 or 90 or 100 or 110 or 120 ? value : 100;

    // work、current 和返回值都使用目标显示器内的局部坐标。
    // current 为 null 时居中，否则保留旧中心并把外窗约束到工作区。
    public static BoundsPx? Calculate(int screenW, int screenH, BoundsPx work,
        int percent = 100, BoundsPx? current = null)
    {
        if (screenW <= 0 || screenH <= 0 || work.Width <= 0 || work.Height <= 0)
            return null;

        int tier = Math.Min(screenW / 16, screenH / 9) switch
        {
            >= 240 => 120,
            >= 160 => 90,
            >= 120 => 80,
            >= 100 => 70,
            _ => 60
        };
        int wanted = (tier * NormalizePercent(percent) + 50) / 100;
        int cap = (int)Math.Min(9L * work.Width / 160, 9L * work.Height / 90);
        int k = Math.Min(wanted, cap);
        if (k < 1) return null;

        int w = 16 * k, h = 9 * k;
        var anchor = current ?? work;
        int x = anchor.X + (anchor.Width - w) / 2;
        int y = anchor.Y + (anchor.Height - h) / 2;
        return new BoundsPx(
            Math.Clamp(x, work.X, work.X + work.Width - w),
            Math.Clamp(y, work.Y, work.Y + work.Height - h), w, h);
    }
}
