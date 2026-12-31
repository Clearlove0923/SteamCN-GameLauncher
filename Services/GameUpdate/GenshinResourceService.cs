using System.Diagnostics;
using SteamCNGameLauncher.Models.Home;
using SteamCNGameLauncher.Services.Home;

namespace SteamCNGameLauncher.Services.GameUpdate;

internal record ResourceCheck(string Message, PatchSource? Update = null, PatchSource? Source = null)
{
    public bool NeedsClient => Update != null;
}
internal record PatchSource(SupportedGameRegistry.Match Match, string Current, string Version, bool IsUpdate = false)
{
    public string GameName => Match.GameId == "zenless-zone-zero" ? "绝区零" : "原神";
}

internal interface IResourceService
{
    bool Supports(SupportedGameRegistry.Match? match, string exe);
    Task<ResourceCheck> CheckAsync(SupportedGameRegistry.Match match, string exe,
        IHomeContentTransport? transport, CancellationToken token);
    void OpenLauncher(string path);
}

internal sealed class GenshinResourceService : IResourceService
{
    public bool Supports(SupportedGameRegistry.Match? match, string exe) =>
        match?.ProviderId == "mihoyo" && Path.IsPathFullyQualified(exe)
        && Path.GetFileName(exe).Equals(match.GameId switch
        {
            "genshin-impact" => "YuanShen.exe",
            "zenless-zone-zero" => "ZenlessZoneZero.exe",
            _ => null
        }, StringComparison.OrdinalIgnoreCase);

    internal static Version ReadLocal(string exe, SupportedGameRegistry.Match match)
    {
        if (!File.Exists(exe) || !new GenshinResourceService().Supports(match, exe))
            throw new InvalidDataException("未找到国服游戏本体。");
        var ini = File.ReadLines(Path.Combine(Path.GetDirectoryName(exe)!, "config.ini"))
            .Select(line => line.Split('=', 2, StringSplitOptions.TrimEntries))
            .Where(pair => pair.Length == 2 && pair[0] is "game_version" or "channel" or "sub_channel")
            .ToDictionary(pair => pair[0], pair => pair[1]);
        if (!Version.TryParse(ini.GetValueOrDefault("game_version"), out var local)
            || local.Build < 0 || local.Revision >= 0
            || !new[] { "channel", "sub_channel" }.All(k => ini.GetValueOrDefault(k) == match.ProviderOptions[k].GetString()))
            throw new InvalidDataException("无法确认国服正式渠道或版本。");
        return local;
    }

    public Task<ResourceCheck> CheckAsync(SupportedGameRegistry.Match match, string exe,
        IHomeContentTransport? transport, CancellationToken token) => Task.Run(async () =>
    {
        var local = ReadLocal(exe, match);
        var unknown = new ResourceCheck("无法确认官方版本，请稍后重试。");
        if (transport == null) return unknown;
        var request = new HomeContentRequest { GameId = match.GameId, ProviderId = "game-release" };
        var response = await transport.FetchAsync(request, token);
        var info = response.Content.UpdateInfo;
        if (response.SchemaVersion != 1 || response.RequestId != request.RequestId ||
            response.ProviderId != request.ProviderId || response.Errors.Count != 0 ||
            !Version.TryParse(info?.Version, out var latest) || latest.Build < 0 || latest.Revision >= 0)
            return unknown;
        if (latest > local) return new ResourceCheck($"本体 {local} → {latest}，点击「更新游戏」检查安装方案。", new(match, local.ToString(), latest.ToString(), true));
        if (latest < local) return new ResourceCheck("本地版本高于正式分支，请核对渠道。");
        if (Version.TryParse(info!.PreDownloadVersion, out var pre) && pre > latest && pre.Build >= 0 && pre.Revision < 0)
            return new ResourceCheck($"{pre} 已开放预下载，仍可启动 {local}。",
                Source: new(match, local.ToString(), pre.ToString()));
        return new ResourceCheck($"游戏本体 {local} 已是最新，暂无预下载。");
    }, token);

    public void OpenLauncher(string path)
    {
        if (!Path.IsPathFullyQualified(path) || !File.Exists(path)
            || !Path.GetExtension(path).Equals(".exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("请先在游戏配置中选择官方启动器 EXE。");
        Process.Start(new ProcessStartInfo(path) { WorkingDirectory = Path.GetDirectoryName(path)!, UseShellExecute = true });
    }
}
