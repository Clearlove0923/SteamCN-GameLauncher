namespace SteamCNGameLauncher.Services.Home;

internal static class HomeVideoLoop
{
    // 用空闲解码槽准备下一轮。短片、未知时长和错过预读窗口时走播放器自带循环。
    internal static bool ShouldPrepare(TimeSpan duration, TimeSpan remaining) =>
        duration.TotalSeconds >= 3 && remaining.TotalMilliseconds is > 200 and <= 1200;

    internal static bool ShouldStart(TimeSpan remaining) =>
        remaining.TotalMilliseconds is > 0 and <= 200;
}
