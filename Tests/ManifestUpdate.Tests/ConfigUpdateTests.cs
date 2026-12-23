using SteamCNGameLauncher.Models;
using SteamCNGameLauncher.Services;

internal static class ConfigUpdateTests
{
    private const string AppId = "4706890";
    private const string DepotId = "4706891";
    private const string LatestBuildId = "26236512";
    private const string LatestManifest = "5084594620537324499";
    private const string PendingBuildId = "26092471";
    private const string PendingManifest = "3646058931896810596";

    public static async Task Run(Action<bool, string> check)
    {
        var pending = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "nte-update-pending.acf"));

        // ---- SteamManifestUpdateGuard.ReadSnapshot ----
        var pendingSnapshot = SteamManifestUpdateGuard.ReadSnapshot(pending);
        check(pendingSnapshot.AppId == AppId && pendingSnapshot.BuildId == PendingBuildId
            && pendingSnapshot.TargetBuildId == LatestBuildId && pendingSnapshot.StateFlags == "6"
            && pendingSnapshot.InstalledDepots.Count == 1
            && pendingSnapshot.InstalledDepots[DepotId] == PendingManifest,
            "ACF snapshot exposes build evidence and installed depot manifests");
        var progressSnapshot = SteamManifestUpdateGuard.ReadSnapshot(pending.Replace("\"StateFlags\" \"6\"",
            "\"StateFlags\" \"6\"\n    \"BytesToDownload\" \"1073741824\"\n    \"BytesDownloaded\" \"536870912\""
            + "\n    \"StagingSize\" \"4096\"\n    \"DownloadType\" \"4\""));
        check(progressSnapshot.BytesToDownload == "1073741824" && progressSnapshot.BytesDownloaded == "536870912"
            && progressSnapshot.StagingSize == "4096" && progressSnapshot.DownloadType == "4",
            "ACF snapshot exposes download progress fields");

        // ---- SteamAutomaticUpdatePlan ----
        var options = new SteamAppSelectionOptions();
        var app = AppInfo();
        var plan = SteamAutomaticUpdatePlan.Create(new SteamResolvedUpdate(app, "fixture", Array.Empty<string>()), options, "");
        check(plan.IsSuccess && plan.Depots.Candidates.Single().Depot.Id == DepotId
            && plan.Depots.Candidates.Single().Manifest == LatestManifest
            && plan.Executable.Candidate?.Path == "Game.exe",
            "automatic update plan selects the compatible depot and sole executable");
        var noManifestPlan = SteamAutomaticUpdatePlan.Create(
            new SteamResolvedUpdate(AppInfo(manifest: ""), "fixture", Array.Empty<string>()), options, "");
        check(!noManifestPlan.IsSuccess && noManifestPlan.Errors.Count == 1
            && noManifestPlan.Errors[0].Contains("没有找到带有可用 public Manifest 的兼容 Depot"),
            "automatic update plan reports missing depot manifests as an error");
        var noNamePlan = SteamAutomaticUpdatePlan.Create(
            new SteamResolvedUpdate(AppInfo(name: "", localizedName: ""), "fixture", Array.Empty<string>()), options, "");
        check(!noNamePlan.IsSuccess && noNamePlan.Errors.Contains("没有获取到合法的显示名称。"),
            "automatic update plan reports missing display name with the established message");

        // ---- ConfigUpdateComparer ----
        var target = TargetPreset();
        var missing = ConfigUpdateComparer.Compare(target, AppId, null, true, plan, "fixture");
        check(missing.State == ConfigUpdateState.UpdateAvailable && missing.CanUpdate
            && missing.LatestBuildId == LatestBuildId && missing.Source == "fixture"
            && missing.Reasons.SequenceEqual(new[] { "缺少配置文件 appmanifest_4706890.acf" }),
            "missing ACF is reported as an available update");

        var clean = ConfigUpdateComparer.Compare(target, AppId, CleanSnapshot(), true, plan, "fixture");
        check(clean.State == ConfigUpdateState.UpToDate && clean.Reasons.Count == 0 && !clean.CanUpdate
            && !clean.HasPresetDrift && clean.LocalBuildId == LatestBuildId,
            "matching ACF, placeholder and preset report up to date");

        var zeroTarget = ConfigUpdateComparer.Compare(target, AppId, CleanSnapshot(targetBuildId: "0"), true, plan, "fixture");
        check(zeroTarget.State == ConfigUpdateState.UpToDate, "zero TargetBuildID is not treated as a conflict");

        var caseInsensitiveExe = TargetPreset();
        caseInsensitiveExe.ExecutableFileName = "game.EXE";
        check(ConfigUpdateComparer.Compare(caseInsensitiveExe, AppId, CleanSnapshot(), true, plan, "fixture").State
            == ConfigUpdateState.UpToDate, "preset executable filename comparison is case-insensitive");

        var pendingResult = ConfigUpdateComparer.Compare(target, AppId, pendingSnapshot, true, plan, "fixture");
        check(pendingResult.State == ConfigUpdateState.UpdateAvailable
            && pendingResult.Reasons.Contains($"BuildID {PendingBuildId} → {LatestBuildId}")
            && pendingResult.Reasons.Any(text => text.StartsWith("更新状态未复位（")
                && text.Contains($"TargetBuildID={LatestBuildId}") && text.Contains("StateFlags=6"))
            && pendingResult.Reasons.Contains("1 个 Depot Manifest 落后"),
            "pending ACF reports build lag, unfinished update state and stale depot manifest");

        var unfinished = ConfigUpdateComparer.Compare(target, AppId,
            CleanSnapshot(bytesToDownload: "1073741824", bytesDownloaded: "536870912", stagingSize: "4096", downloadType: "4"),
            true, plan, "fixture");
        check(unfinished.State == ConfigUpdateState.UpdateAvailable
            && unfinished.Reasons.SequenceEqual(new[] { "更新状态未复位（待下载 512 MB、暂存区未清空、DownloadType=4）" }),
            "download residue alone is reported as unfinished update state");

        var noPlaceholder = ConfigUpdateComparer.Compare(target, AppId, CleanSnapshot(), false, plan, "fixture");
        check(noPlaceholder.State == ConfigUpdateState.UpdateAvailable
            && noPlaceholder.Reasons.SequenceEqual(new[] { "占位 EXE 不存在：Game.exe" }),
            "missing placeholder EXE is reported as an available update");

        var stalePreset = StalePreset();
        var staleResult = ConfigUpdateComparer.Compare(stalePreset, AppId, CleanSnapshot(), true, plan, "fixture");
        check(staleResult.State == ConfigUpdateState.UpToDate && staleResult.Reasons.Count == 0
            && staleResult.LocalBuildId == LatestBuildId && staleResult.CanUpdate && staleResult.HasPresetDrift
            && !staleResult.NeedsConfigUpdate
            && staleResult.PresetSyncReasons.Contains($"预设 BuildID {PendingBuildId} → {LatestBuildId}")
            && staleResult.PresetSyncReasons.Contains("预设 Depot 清单将更新")
            && staleResult.PresetSyncReasons.Contains("预设 Steam 占位文件名将更新：Old.exe → Game.exe")
            && staleResult.PresetSyncReasons.Contains("预设显示名称将更新：旧名称 → 异环")
            && staleResult.PresetSyncReasons.Contains("预设安装目录名将更新：OldDir → NTE"),
            "stale saved preset fields stay up to date and are reported as preset drift only");

        var staleBoth = ConfigUpdateComparer.Compare(stalePreset, AppId, pendingSnapshot, true, plan, "fixture");
        check(staleBoth.State == ConfigUpdateState.UpdateAvailable && staleBoth.NeedsConfigUpdate
            && staleBoth.Reasons.All(text => !text.StartsWith("预设"))
            && staleBoth.Reasons.Contains("1 个 Depot Manifest 落后")
            && staleBoth.PresetSyncReasons.Contains($"预设 BuildID {PendingBuildId} → {LatestBuildId}")
            && staleBoth.PresetSyncReasons.Contains("预设 Depot 清单将更新"),
            "stale preset list stays separate from the ACF update reasons");

        var wrongApp = ConfigUpdateComparer.Compare(target, AppId, CleanSnapshot(appId: "999"), true, plan, "fixture");
        check(wrongApp.State == ConfigUpdateState.Unconfirmed
            && wrongApp.Reasons.Single().Contains("AppID（999）不匹配"),
            "ACF with a different AppID is unconfirmed");

        var conflict = ConfigUpdateComparer.Compare(target, AppId,
            CleanSnapshot(buildId: PendingBuildId, targetBuildId: "26236511"), true, plan, "fixture");
        check(conflict.State == ConfigUpdateState.Unconfirmed
            && conflict.Reasons.Single().Contains("版本信息冲突：Steam 记录的目标 BuildID 为 26236511，最新信息为 26236512。"),
            "ACF target build conflict is unconfirmed");

        var ahead = ConfigUpdateComparer.Compare(target, AppId, CleanSnapshot(buildId: "26236513"), true, plan, "fixture");
        check(ahead.State == ConfigUpdateState.Unconfirmed
            && ahead.Reasons.Single().Contains("无法确认最新版本：现有 BuildID 为 26236513"),
            "local build newer than metadata is unconfirmed (no automatic rollback)");

        var invalidTarget = ConfigUpdateComparer.Compare(target, AppId, CleanSnapshot(targetBuildId: "unknown"), true, plan, "fixture");
        check(invalidTarget.State == ConfigUpdateState.Unconfirmed
            && invalidTarget.Reasons.Single().Contains("TargetBuildID 无效"),
            "invalid TargetBuildID in ACF is unconfirmed");

        var failedPlan = ConfigUpdateComparer.Compare(target, AppId, CleanSnapshot(), true, noManifestPlan, "fixture");
        check(failedPlan.State == ConfigUpdateState.Unconfirmed && failedPlan.Reasons.SequenceEqual(noManifestPlan.Errors),
            "failed automatic plan surfaces its errors as unconfirmed");

        // ---- ConfigUpdateCheckService / SteamConfigUpdateService ----
        var root = Path.Combine(AppContext.BaseDirectory, "config-update-" + Guid.NewGuid().ToString("N"));
        var steamInstall = Path.Combine(root, "Steam");
        var library = Path.Combine(root, "Library");
        var steamapps = Path.Combine(library, "steamapps");
        var acfPath = Path.Combine(steamapps, $"appmanifest_{AppId}.acf");
        var placeholderPath = Path.Combine(steamapps, "common", "NTE", "Game.exe");
        var backups = Path.Combine(root, "backups");
        Directory.CreateDirectory(steamapps);
        Directory.CreateDirectory(steamInstall);
        try
        {
            await File.WriteAllTextAsync(acfPath, pending);
            var settings = new AppSettings
            {
                SteamInstallPath = steamInstall,
                SteamLibraryPath = library,
                SteamId = "76561198000000000",
            };
            var remote = new Fixed(app);
            var checkService = new ConfigUpdateCheckService(remote);

            var direct = TargetPreset();
            direct.HomeLaunchModeId = HomeLaunchModeIds.DirectCn;
            var directResult = await checkService.CheckAsync(direct, settings);
            check(directResult.State == ConfigUpdateState.NotApplicable, "non Steam-CN launch mode is not applicable");
            var invalidId = TargetPreset();
            invalidId.AppId = "abc";
            var invalidIdResult = await checkService.CheckAsync(invalidId, settings);
            check(invalidIdResult.State == ConfigUpdateState.NotApplicable, "invalid AppID is not applicable");
            check(remote.Calls == 0, "not applicable presets never query remote metadata");

            var noSettings = await checkService.CheckAsync(TargetPreset(), new AppSettings());
            check(noSettings.State == ConfigUpdateState.Unconfirmed
                && noSettings.Reasons.Single().Contains("未配置 Steam 安装路径"),
                "missing Steam paths are unconfirmed");
            var offline = await new ConfigUpdateCheckService(new Failing()).CheckAsync(TargetPreset(), settings);
            check(offline.State == ConfigUpdateState.Unconfirmed
                && offline.Reasons.Any(text => text.Contains("fixture failure")),
                "metadata failure is unconfirmed with diagnostics");

            var detected = await checkService.CheckAsync(stalePreset, settings);
            check(detected.State == ConfigUpdateState.UpdateAvailable && detected.CanUpdate
                && detected.LatestBuildId == LatestBuildId && detected.LocalBuildId == PendingBuildId
                && detected.Source == "fixture"
                && detected.Reasons.Contains($"BuildID {PendingBuildId} → {LatestBuildId}")
                && detected.Reasons.Any(text => text.StartsWith("更新状态未复位（"))
                && detected.Reasons.Contains("1 个 Depot Manifest 落后")
                && detected.Reasons.Contains("占位 EXE 不存在：Game.exe")
                && detected.Reasons.All(text => !text.StartsWith("预设"))
                && detected.PresetSyncReasons.Contains($"预设 BuildID {PendingBuildId} → {LatestBuildId}"),
                "check service reports pending ACF, missing placeholder and separate stale preset reasons");
            check(!File.Exists(placeholderPath) && await File.ReadAllTextAsync(acfPath) == pending
                && !Directory.Exists(backups),
                "detection is read-only: no placeholder, ACF change or backup");

            var reported = new List<ConfigUpdateCheckProgress>();
            var results = await checkService.CheckAllAsync(new[] { TargetPreset(), stalePreset }, settings,
                new SyncProgress<ConfigUpdateCheckProgress>(update => { lock (reported) reported.Add(update); }));
            int[] completedCounts;
            lock (reported)
                completedCounts = reported.Select(update => update.Completed).OrderBy(count => count).ToArray();
            check(results.Count == 2
                && results[0].State == ConfigUpdateState.UpdateAvailable
                && !results[0].HasPresetDrift
                && results[1].State == ConfigUpdateState.UpdateAvailable
                && results[1].Reasons.All(text => !text.StartsWith("预设"))
                && results[1].PresetSyncReasons.Contains($"预设 BuildID {PendingBuildId} → {LatestBuildId}")
                && reported.Count == 2 && completedCounts.SequenceEqual(new[] { 1, 2 })
                && reported.All(update => update.Total == 2 && update.Result != null)
                && reported.Any(update => update.Result?.PresetId == stalePreset.Id),
                "check-all reports progress and per-preset results in order");

            try
            {
                await checkService.CheckAllAsync(new[] { stalePreset }, settings, null, new CancellationToken(true));
                check(false, "cancelled check-all must throw");
            }
            catch (OperationCanceledException) { check(true, "cancelled check-all stops immediately"); }

            CustomManifestPreset? persisted = null;
            var updateService = new SteamConfigUpdateService(remote,
                preset => { persisted = preset; return true; }, backups);
            var outcome = await updateService.ApplyAsync(stalePreset, settings);
            var written = await File.ReadAllTextAsync(acfPath);
            var writtenSnapshot = SteamManifestUpdateGuard.ReadSnapshot(written);
            check(outcome.Changed && outcome.ExeCreated && outcome.BuildId == LatestBuildId
                && outcome.DepotIds.SequenceEqual(new[] { DepotId }) && outcome.Source == "fixture"
                && outcome.BackupPath != null && File.Exists(outcome.BackupPath)
                && await File.ReadAllTextAsync(outcome.BackupPath) == pending,
                "update service writes ACF with backup and creates placeholder");
            check(writtenSnapshot.AppId == AppId && writtenSnapshot.BuildId == LatestBuildId
                && writtenSnapshot.TargetBuildId == "0" && writtenSnapshot.StateFlags == "4"
                && writtenSnapshot.InstalledDepots[DepotId] == LatestManifest
                && writtenSnapshot.BytesToDownload == "0" && writtenSnapshot.StagingSize == "0"
                && File.Exists(placeholderPath),
                "written ACF carries the fresh build and depot manifest; placeholder EXE exists");
            check(persisted != null && persisted.Id == "config-update-test" && persisted.Name == "异环"
                && persisted.AppId == AppId && persisted.BuildId == LatestBuildId
                && persisted.DepotId == DepotId && persisted.Manifest == LatestManifest
                && persisted.SteamDepots.Single().DepotId == DepotId
                && persisted.SteamDepots.Single().ManifestId == LatestManifest
                && persisted.GameDisplayName == "异环" && persisted.InstallDir == "NTE"
                && persisted.ExecutableFileName == "Game.exe" && persisted.Language == "schinese"
                && persisted.HomeLaunchModeId == HomeLaunchModeIds.SteamCn,
                "update service persists the refreshed preset fields");

            var recheck = await checkService.CheckAsync(persisted!, settings);
            check(recheck.State == ConfigUpdateState.UpToDate && recheck.Reasons.Count == 0
                && !recheck.HasPresetDrift && !recheck.CanUpdate && recheck.LocalBuildId == LatestBuildId,
                "re-check after update reports up to date");

            // 真实场景：ACF 已由其他工具更新到最新，但 SteamCN 助手保存的预设仍是旧值。
            var driftOnly = await checkService.CheckAsync(stalePreset, settings);
            check(driftOnly.State == ConfigUpdateState.UpToDate && driftOnly.Reasons.Count == 0
                && driftOnly.LocalBuildId == LatestBuildId && driftOnly.HasPresetDrift
                && driftOnly.CanUpdate && !driftOnly.NeedsConfigUpdate
                && driftOnly.PresetSyncReasons.Contains($"预设 BuildID {PendingBuildId} → {LatestBuildId}")
                && driftOnly.PresetSyncReasons.Contains("预设 Depot 清单将更新"),
                "up-to-date ACF with stale saved preset stays up to date and only flags preset drift");

            var variant = written + "\n\n";
            await File.WriteAllTextAsync(acfPath, variant);
            var withPaths = stalePreset.Clone();
            withPaths.ClientExePath = @"X:\Genshin Impact Game\YuanShen.exe";
            withPaths.LauncherExePath = @"X:\miHoYo Launcher\launcher.exe";
            var syncOnly = await updateService.ApplyAsync(withPaths, settings, presetOnly: true);
            check(!syncOnly.Changed && syncOnly.BackupPath == null && await File.ReadAllTextAsync(acfPath) == variant
                && persisted!.ClientExePath == withPaths.ClientExePath && persisted.LauncherExePath == withPaths.LauncherExePath
                && persisted.HomeLaunchModeId == withPaths.HomeLaunchModeId,
                "preset-only sync preserves ACF formatting and real Genshin launch paths");
            await File.WriteAllTextAsync(acfPath, pending);
            try
            {
                await updateService.ApplyAsync(stalePreset, settings, presetOnly: true);
                check(false, "preset-only must not upgrade to ACF write");
            }
            catch (SteamAppInfoException) { check(await File.ReadAllTextAsync(acfPath) == pending, "stale sync plan refuses writes"); }

            var duplicate = stalePreset.Clone();
            duplicate.Id = "duplicate";
            settings.CustomManifestPresets.Add(duplicate);
            try
            {
                await updateService.ApplyAsync(stalePreset, settings);
                check(false, "duplicate Steam AppID must stop");
            }
            catch (SteamAppInfoException) { check(await File.ReadAllTextAsync(acfPath) == pending, "duplicate AppID protected"); }
            settings.CustomManifestPresets.Remove(duplicate);
            File.Delete(placeholderPath);
            var saveFailure = new SteamConfigUpdateService(remote, _ => false, backups);
            try
            {
                await saveFailure.ApplyAsync(stalePreset, settings);
                check(false, "failed persistence should throw");
            }
            catch (IOException)
            {
                check(await File.ReadAllTextAsync(acfPath) == pending && !File.Exists(placeholderPath),
                    "failed persistence rolls back ACF and newly created placeholder");
            }

            var conflictLibrary = Path.Combine(root, "conflict");
            var conflictAcf = Path.Combine(conflictLibrary, "steamapps", $"appmanifest_{AppId}.acf");
            Directory.CreateDirectory(Path.GetDirectoryName(conflictAcf)!);
            await File.WriteAllTextAsync(conflictAcf, pending);
            var conflictSettings = new AppSettings
            {
                SteamInstallPath = steamInstall,
                SteamLibraryPath = conflictLibrary,
                SteamId = "76561198000000000",
            };
            persisted = null;
            var conflictService = new SteamConfigUpdateService(
                new Fixed(AppInfo(build: "26236513", manifest: "6000000000000000001")),
                preset => { persisted = preset; return true; }, Path.Combine(root, "conflict-backups"));
            try
            {
                await conflictService.ApplyAsync(TargetPreset(), conflictSettings);
                check(false, "conflicting target build must not be written");
            }
            catch (SteamAppInfoException)
            {
                check(await File.ReadAllTextAsync(conflictAcf) == pending && persisted == null
                    && !Directory.Exists(Path.Combine(conflictLibrary, "steamapps", "common")),
                    "conflicting update leaves ACF, preset and game directory untouched");
            }
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }

        // ---- SteamRestartService ----
        const string steamExe = @"C:\Steam\steam.exe";
        static Func<TimeSpan, TimeSpan, CancellationToken, Task<bool>> Wait(bool exited)
            => (_, _, _) => Task.FromResult(exited);

        check(SteamRestartService.FindRunningGame([new CustomManifestPreset
            { ClientExePath = Environment.ProcessPath! }]) != null, "running configured process prevents restart");
        var calls = new List<string>();
        var stages = new List<string>();
        var restart = new SteamRestartService(TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(1), TimeSpan.Zero,
            isSteamRunning: () => true,
            startProcess: (file, args, _) => calls.Add($"{file}|{args}"),
            waitForExit: Wait(true),
            resolvedExecutable: steamExe);
        var restarted = await restart.RestartAsync(@"D:\CustomSteam", new SyncProgress<string>(stages.Add));
        check(restarted.Status == SteamRestartStatus.Restarted && restarted.IsSuccess
            && calls.SequenceEqual(new[] { $"{steamExe}|-shutdown", $"{steamExe}|" })
            && stages.SequenceEqual(new[] { "正在关闭 Steam…", "正在启动 Steam…" }),
            "restart asks running Steam to shut down, waits for exit, then launches it again");

        var drift = await restart.RestartAsync("", expectedConfigs: new Dictionary<string, string>
            { [Path.Combine(AppContext.BaseDirectory, "Fixtures", "nte-update-pending.acf")] = "different" });
        check(drift.Status == SteamRestartStatus.ConfigurationChanged && !drift.IsSuccess
            && calls.Count == 4, "changed ACF after shutdown warns but still relaunches Steam");
        calls.Clear();
        restart = new SteamRestartService(TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(1), TimeSpan.Zero,
            isSteamRunning: () => false,
            startProcess: (file, args, _) => calls.Add($"{file}|{args}"),
            waitForExit: (_, _, _) => throw new Exception("wait must not be called when Steam is not running"),
            resolvedExecutable: steamExe);
        var startedDirectly = await restart.RestartAsync("");
        check(startedDirectly.Status == SteamRestartStatus.Started && startedDirectly.IsSuccess
            && calls.SequenceEqual(new[] { $"{steamExe}|" }),
            "restart launches Steam directly when it is not running");

        calls.Clear();
        restart = new SteamRestartService(TimeSpan.FromSeconds(2), TimeSpan.FromMilliseconds(1), TimeSpan.Zero,
            isSteamRunning: () => true,
            startProcess: (file, args, _) => calls.Add($"{file}|{args}"),
            waitForExit: Wait(false),
            resolvedExecutable: steamExe);
        var timedOut = await restart.RestartAsync("");
        check(timedOut.Status == SteamRestartStatus.ShutdownTimedOut && !timedOut.IsSuccess
            && calls.SequenceEqual(new[] { $"{steamExe}|-shutdown" })
            && timedOut.Message.Contains("没有强制结束"),
            "restart stops without forcing Steam when shutdown times out");

        calls.Clear();
        restart = new SteamRestartService(TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(1), TimeSpan.Zero,
            isSteamRunning: () => true,
            startProcess: (file, args, _) => calls.Add($"{file}|{args}"),
            waitForExit: Wait(true),
            resolvedExecutable: null);
        var missingExe = await restart.RestartAsync("");
        check(missingExe.Status == SteamRestartStatus.SteamExecutableMissing && !missingExe.IsSuccess && calls.Count == 0,
            "restart reports missing steam.exe without touching processes");

        restart = new SteamRestartService(TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(1), TimeSpan.Zero,
            isSteamRunning: () => true,
            startProcess: (_, _, _) => throw new InvalidOperationException("boom"),
            waitForExit: Wait(true),
            resolvedExecutable: steamExe);
        var shutdownFailed = await restart.RestartAsync("");
        check(shutdownFailed.Status == SteamRestartStatus.ShutdownFailed && shutdownFailed.Message.Contains("boom"),
            "shutdown request failure is reported");

        var startCount = 0;
        restart = new SteamRestartService(TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(1), TimeSpan.Zero,
            isSteamRunning: () => true,
            startProcess: (_, _, _) => { if (++startCount == 2) throw new InvalidOperationException("boom"); },
            waitForExit: Wait(true),
            resolvedExecutable: steamExe);
        var launchFailed = await restart.RestartAsync("");
        check(launchFailed.Status == SteamRestartStatus.LaunchFailed && launchFailed.Message.Contains("重新启动失败"),
            "launch failure after shutdown is reported separately");

        try
        {
            await restart.RestartAsync("", null, new CancellationToken(true));
            check(false, "cancelled restart must throw");
        }
        catch (OperationCanceledException) { check(true, "cancelled restart stops before touching processes"); }
    }

    private static SteamAppInfo AppInfo(string build = LatestBuildId, string manifest = LatestManifest,
        string executable = "Game.exe", string name = "NTE", string localizedName = "异环", string installDir = "NTE") => new(
        AppId,
        name,
        new Dictionary<string, string> { ["schinese"] = localizedName },
        installDir,
        new Dictionary<string, string> { ["public"] = build },
        new[]
        {
            new SteamDepotInfo(DepotId, "Base", new SteamPlatformFilter("windows", "64", "schinese"), "0",
                new Dictionary<string, string> { ["public"] = manifest }),
        },
        new[]
        {
            new SteamLaunchInfo("0", "", executable, "", "default", new SteamPlatformFilter("windows", "64", "")),
        })
    { Source = "fixture" };

    private static CustomManifestPreset TargetPreset() => new()
    {
        Id = "config-update-test",
        Name = "异环",
        AppId = AppId,
        DepotId = DepotId,
        Manifest = LatestManifest,
        BuildId = LatestBuildId,
        SteamDepots = new List<SteamDepotConfig> { new() { DepotId = DepotId, ManifestId = LatestManifest } },
        GameDisplayName = "异环",
        InstallDir = "NTE",
        ExecutableFileName = "Game.exe",
        Language = "schinese",
        HomeLaunchModeId = HomeLaunchModeIds.SteamCn,
    };

    private static CustomManifestPreset StalePreset()
    {
        var preset = TargetPreset();
        preset.BuildId = PendingBuildId;
        preset.DepotId = DepotId;
        preset.Manifest = PendingManifest;
        preset.SteamDepots = new List<SteamDepotConfig> { new() { DepotId = DepotId, ManifestId = PendingManifest } };
        preset.ExecutableFileName = "Old.exe";
        preset.GameDisplayName = "旧名称";
        preset.InstallDir = "OldDir";
        return preset;
    }

    private static SteamAcfSnapshot CleanSnapshot(string appId = AppId, string buildId = LatestBuildId,
        string targetBuildId = "", string stateFlags = "4", string manifest = LatestManifest,
        string bytesToDownload = "0", string bytesDownloaded = "0", string stagingSize = "0",
        string downloadType = "1") => new(
        appId, buildId, targetBuildId, stateFlags,
        new Dictionary<string, string> { [DepotId] = manifest },
        bytesToDownload, bytesDownloaded, stagingSize, downloadType);

    private sealed class Fixed(SteamAppInfo app) : ISteamAppInfoService
    {
        public int Calls { get; private set; }

        public Task<SteamAppInfo> GetAppInfoAsync(string appId, CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(app);
        }
    }

    private sealed class Failing : ISteamAppInfoService
    {
        public Task<SteamAppInfo> GetAppInfoAsync(string appId, CancellationToken cancellationToken = default)
            => Task.FromException<SteamAppInfo>(new SteamAppInfoException("fixture failure"));
    }

    private sealed class SyncProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }
}