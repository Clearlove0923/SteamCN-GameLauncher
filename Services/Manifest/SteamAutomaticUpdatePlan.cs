using SteamCNGameLauncher.Models;

namespace SteamCNGameLauncher.Services;

/// <summary>
/// 「一键更新」的候选计划：由已解析的快照推导将要写入的 Depot 集合、占位 EXE 与阻塞错误。
/// 配置页的一键更新、更新检测与配置更新页共用同一套规则，避免两套判定漂移。
/// </summary>
public sealed record SteamAutomaticUpdatePlan(
    SteamAppSelection Selection,
    AutomaticDepotSetResult Depots,
    AutomaticCandidateResult<SteamExecutableCandidate> Executable,
    IReadOnlyList<string> Errors)
{
    public bool IsSuccess => Errors.Count == 0;

    public static SteamAutomaticUpdatePlan Create(
        SteamResolvedUpdate resolved, SteamAppSelectionOptions options, string currentExecutable)
    {
        ArgumentNullException.ThrowIfNull(resolved);
        ArgumentNullException.ThrowIfNull(options);

        var selection = SteamAppSelectionService.Select(resolved.App, options);
        // Depot 是一个安装集合：所有通过平台、架构、语言和 DLC 过滤且拥有
        // public Manifest 的候选都会按上游顺序共同写入。
        var depots = SteamAppSelectionService.ChooseDepotsForAutomaticUpdate(selection);
        var executable = SteamAppSelectionService.ChooseExecutableForAutomaticUpdate(selection, currentExecutable ?? "");

        var errors = new List<string>();
        if (!string.IsNullOrWhiteSpace(depots.Error)) errors.Add(depots.Error);
        if (!string.IsNullOrWhiteSpace(executable.Error)) errors.Add(executable.Error);
        if (string.IsNullOrWhiteSpace(selection.DisplayName)) errors.Add("没有获取到合法的显示名称。");
        if (string.IsNullOrWhiteSpace(selection.InstallDirectory)) errors.Add("没有获取到合法的安装目录名。");
        if (string.IsNullOrWhiteSpace(selection.BuildId)) errors.Add("public 分支没有可用 BuildID。");

        return new SteamAutomaticUpdatePlan(selection, depots, executable, errors);
    }
}