using System.Diagnostics;
using SteamCNGameLauncher.Models;
using SteamCNGameLauncher.Services;

internal static class DownloadCacheTests
{
    public static async Task Run(Action<bool, string> check)
    {
        var pending = await File.ReadAllTextAsync(
            Path.Combine(AppContext.BaseDirectory, "Fixtures", "nte-update-pending.acf"));

        // ---- ACF 下载状态识别与原地复位 ----
        static bool NeedsRepair(SteamAcfSnapshot snapshot) => SteamDownloadState.Analyze(snapshot, 26236512).NeedsRepair;
        var pendingSnapshot = SteamManifestUpdateGuard.ReadSnapshot(pending);
        check(NeedsRepair(pendingSnapshot),
            "pending ACF is recognized as needing download state repair");
        var resetPending = SteamDownloadCacheService.ResetAcfDownloadState(pending);
        var resetSnapshot = SteamManifestUpdateGuard.ReadSnapshot(resetPending);
        check(resetSnapshot.TargetBuildId == "0" && resetSnapshot.StateFlags == "4"
            && resetSnapshot.BuildId == "26092471" && resetSnapshot.AppId == "4706890"
            && resetSnapshot.InstalledDepots.Count == 1
            && resetSnapshot.InstalledDepots["4706891"] == "3646058931896810596"
            && !NeedsRepair(resetSnapshot),
            "reset clears download residue while preserving BuildID, AppID and InstalledDepots");
        check(resetPending.Contains("\"buildid\" \"26092471\"") && resetPending.Contains("\"StateFlags\" \"4\""),
            "reset keeps the original ACF layout and replaces StateFlags in place");

        var residueFields = pending.Replace("\"StateFlags\" \"6\"",
            "\"StateFlags\" \"6\"\n    \"BytesToDownload\" \"1073741824\"\n    \"BytesDownloaded\" \"536870912\""
            + "\n    \"StagingSize\" \"4096\"\n    \"BytesToStage\" \"8192\"\n    \"BytesStaged\" \"4000\""
            + "\n    \"UpdateResult\" \"2\"\n    \"DownloadType\" \"4\"");
        var residueReset = SteamManifestUpdateGuard.ReadSnapshot(
            SteamDownloadCacheService.ResetAcfDownloadState(residueFields));
        check(residueReset.BytesToDownload == "0" && residueReset.BytesDownloaded == "0"
            && residueReset.StagingSize == "0" && residueReset.DownloadType == "1"
            && !NeedsRepair(residueReset),
            "reset clears byte counters, staging size and DownloadType=4");
        check(!NeedsRepair(
                SteamManifestUpdateGuard.ReadSnapshot(CleanAcf("4706890"))),
            "clean ACF does not need download state repair");

        var nestedAcf = "\"AppState\"\n{\n    \"appid\" \"123\"\n    \"buildid\" \"10\"\n"
            + "    \"StateFlags\" \"6\"\n    \"Nested\"\n    {\n        \"StateFlags\" \"6\"\n        \"TargetBuildID\" \"999\"\n    }\n}\n";
        var nestedReset = SteamDownloadCacheService.ResetAcfDownloadState(nestedAcf);
        check(nestedReset.Contains("\"StateFlags\" \"4\"")
            && nestedReset.Contains("        \"StateFlags\" \"6\"")
            && nestedReset.Contains("        \"TargetBuildID\" \"999\""),
            "reset only touches direct AppState fields and leaves nested blocks unchanged");

        try
        {
            SteamDownloadCacheService.ResetAcfDownloadState("\"AppState\" { \"appid\" \"123\"");
            check(false, "malformed ACF reset must fail");
        }
        catch (SteamAppInfoException) { check(true, "malformed ACF is rejected before reset"); }
        try
        {
            SteamDownloadCacheService.ResetAcfDownloadState(
                "\"AppState\" { \"appid\" \"123\" \"StateFlags\" \"6\" \"stateflags\" \"6\" }");
            check(false, "duplicate ACF fields reset must fail");
        }
        catch (SteamAppInfoException) { check(true, "duplicate ACF fields are rejected before reset"); }

        // ---- 扫描：仅匹配已添加的 Steam 玩国服游戏 ----
        var root = Path.Combine(AppContext.BaseDirectory, "download-cache-" + Guid.NewGuid().ToString("N"));
        var library = Path.Combine(root, "Library");
        var steamapps = Path.Combine(library, "steamapps");
        var downloading = Path.Combine(steamapps, "downloading");
        var temp = Path.Combine(steamapps, "temp");
        var outside = Path.Combine(root, "outside");
        var backups = Path.Combine(root, "backups");
        Directory.CreateDirectory(downloading);
        Directory.CreateDirectory(temp);
        Directory.CreateDirectory(outside);
        try
        {
            var gameA = Preset("a", "异环", "4706890");
            gameA.BuildId = "26236512";
            var gameB = Preset("b", "测试游戏B", " 4706891 ");
            var gameC = Preset("c", "链接游戏", "4706894");
            var gameD = Preset("d", "畸形配置游戏", "4706895");
            var gameE = Preset("e", "只读文件游戏", "4706896");
            var builtIn = Preset("builtin", "内置", "4706892", builtIn: true);
            var direct = Preset("direct", "直连", "4706893", HomeLaunchModeIds.DirectCn);
            var invalid = Preset("bad", "无ID", "abc");
            var duplicate = Preset("a2", "重复异环", "4706890");
            var presets = new List<CustomManifestPreset>
            {
                gameA, gameB, gameC, gameD, gameE, builtIn, direct, invalid, duplicate,
            };

            await File.WriteAllTextAsync(Path.Combine(steamapps, "appmanifest_4706890.acf"), pending);
            await File.WriteAllTextAsync(Path.Combine(steamapps, "appmanifest_4706891.acf"), CleanAcf("4706891"));

            WriteFile(Path.Combine(downloading, "4706890", "chunk_a.bin"), new byte[2048]);
            WriteFile(Path.Combine(downloading, "4706890", "sub", "chunk_b.bin"), new byte[1024]);
            WriteFile(Path.Combine(temp, "4706890", "state.tmp"), new byte[512]);
            WriteFile(Path.Combine(downloading, "4706891", "only.bin"), new byte[100]);
            WriteFile(Path.Combine(temp, "4706891"), new byte[20]);
            WriteFile(Path.Combine(downloading, "9999999", "unadded.bin"), new byte[5000]);
            WriteFile(Path.Combine(downloading, "4706892", "builtin.bin"), new byte[64]);
            WriteFile(Path.Combine(downloading, "4706893", "direct.bin"), new byte[64]);
            WriteFile(Path.Combine(downloading, "4706894_placeholder"), new byte[1]);

            // 删除占位文件后为 gameC 的缓存目录创建目录联接，扫描必须跳过它且不能读取目标内容。
            File.Delete(Path.Combine(downloading, "4706894_placeholder"));
            WriteFile(Path.Combine(outside, "important.dat"), new byte[123]);
            CreateJunction(Path.Combine(downloading, "4706894"), outside);
            WriteFile(Path.Combine(downloading, "4706895", "nested", "bad.bin"), new byte[30]);
            await File.WriteAllTextAsync(Path.Combine(steamapps, "appmanifest_4706895.acf"), "not a valid acf");
            WriteFile(Path.Combine(downloading, "4706896", "readonly.bin"), new byte[40]);
            File.SetAttributes(Path.Combine(downloading, "4706896", "readonly.bin"), FileAttributes.ReadOnly);

            var settings = new AppSettings { SteamLibraryPath = library };
            var steamRunning = false;
            var service = new SteamDownloadCacheService(new ManifestFileService(backups), () => steamRunning);
            var scan = service.Scan(settings, presets);
            check(scan.Items.Count == 7 && scan.Items.Count(i => i.IsReset) == 1, "scan lists only caches of saved Steam-CN games (including duplicate AppID once)");
            check(scan.Errors.Count == 2 && scan.Errors.Any(e => e.Contains("重解析点") && e.Contains("4706894")),
                "scan skips a cache directory that is a reparse point and reports it");
            check(!scan.Items.Any(item => item.AppId is "9999999" or "4706892" or "4706893" or "4706894"),
                "scan excludes unadded, built-in, direct-CN and linked games");

            var aDownloading = scan.Items.Single(item => item.AppId == "4706890"
                && item.Kind == SteamDownloadCacheKind.Downloading);
            var aTemp = scan.Items.Single(item => item.AppId == "4706890"
                && item.Kind == SteamDownloadCacheKind.Temp);
            var bDownloading = scan.Items.Single(item => item.AppId == "4706891"
                && item.Kind == SteamDownloadCacheKind.Downloading);
            var bTemp = scan.Items.Single(item => item.AppId == "4706891"
                && item.Kind == SteamDownloadCacheKind.Temp);
            check(aDownloading.Bytes == 3072 && aDownloading.FileCount == 2 && aDownloading.AcfNeedsStateRepair,
                "downloading cache reports recursive size, file count and dirty ACF flag");
            check(aTemp.Bytes == 512 && aTemp.FileCount == 1 && aTemp.AcfNeedsStateRepair,
                "temp cache reports size and dirty ACF flag");
            check(!bDownloading.AcfNeedsStateRepair && !bTemp.AcfNeedsStateRepair,
                "clean ACF is not marked as needing download state repair");
            check(scan.TotalBytes == 3072 + 512 + 100 + 20 + 30 + 40,
                "scan total bytes only sums matched caches of saved games");
            check(scan.Items.All(item => item.PresetId is not "a2" && item.PresetId is not "builtin"),
                "duplicate AppID and built-in presets are not listed as separate entries");

            var emptySettings = service.Scan(new AppSettings(), presets);
            check(emptySettings.Items.Count == 0 && emptySettings.Errors.Single().Contains("SteamLibrary"),
                "scan reports missing SteamLibrary configuration");
            var missingLibrary = service.Scan(new AppSettings { SteamLibraryPath = Path.Combine(root, "none") }, presets);
            check(missingLibrary.Items.Count == 0 && missingLibrary.Errors.Single().Contains("steamapps"),
                "scan reports a missing steamapps directory");

            // ---- 清理：选择性删除 + 仅复位所选游戏的异常 ACF ----
            var acfA = Path.Combine(steamapps, "appmanifest_4706890.acf");
            var resetItem = scan.Items.Single(i => i.IsReset);
            steamRunning = true;
            var blocked = await service.CleanupAsync(settings, presets, [aDownloading, resetItem]);
            check(blocked.Failures.Count == 1 && blocked.ResetFailures.Count == 1 &&
                Directory.Exists(aDownloading.Path) && await File.ReadAllTextAsync(acfA) == pending,
                "Steam running blocks both deletion and ACF write");
            check(aDownloading.Warning != null && bDownloading.Warning != null,
                "pending and recently written downloads require explicit confirmation");
            var standaloneBlocked = await service.CleanupAsync(settings, presets, [resetItem]);
            check(standaloneBlocked.ResetFailures.Count == 1 && await File.ReadAllTextAsync(acfA) == pending,
                "Steam running blocks a standalone reset");
            steamRunning = false;
            await File.WriteAllTextAsync(acfA, pending + " ");
            var changedTask = await service.CleanupAsync(settings, presets, [aDownloading, resetItem]);
            check(changedTask.Failures.Count == 1 && changedTask.ResetFailures.Count == 1 &&
                Directory.Exists(aDownloading.Path) && await File.ReadAllTextAsync(acfA) == pending + " ",
                "a new download task protects both cache and manifest");
            await File.WriteAllTextAsync(acfA, pending);
            var cleanupA = await service.CleanupAsync(settings, presets, [aDownloading, resetItem]);
            check(cleanupA.DeletedCount == 1 && cleanupA.RemovedBytes == 3072 && cleanupA.Failures.Count == 0,
                "cleanup deletes only the selected cache entry and reports freed bytes");
            check(!Directory.Exists(Path.Combine(downloading, "4706890"))
                && Directory.Exists(Path.Combine(temp, "4706890"))
                && Directory.Exists(Path.Combine(downloading, "9999999")),
                "unselected cache, temp cache and unadded game cache remain untouched");
            var resetA = SteamManifestUpdateGuard.ReadSnapshot(await File.ReadAllTextAsync(acfA));
            check(cleanupA.ResetAppIds.SequenceEqual(new[] { "4706890" })
                && resetA.TargetBuildId == "0" && resetA.StateFlags == "4" && resetA.BuildId == "26092471"
                && cleanupA.WrittenConfigs.ContainsKey(acfA) && cleanupA.WrittenConfigs[acfA] == await File.ReadAllTextAsync(acfA),
                "cleanup resets the selected game's dirty ACF and returns the written content for restart verification");
            var backupFiles = Directory.GetFiles(Path.Combine(backups, "4706890"), "*.acf");
            check(backupFiles.Length == 1 && await File.ReadAllTextAsync(backupFiles[0]) == pending,
                "ACF reset creates a backup containing the original pending content");

            var old = DateTime.UtcNow.AddDays(-1);
            File.SetLastWriteTimeUtc(bTemp.Path, old);
            var aged = service.Scan(settings, [gameB]).Items.Single(i => i.Kind == SteamDownloadCacheKind.Temp);
            check(aged.Warning == null && aged.Status.Contains("疑似残留"), "old cache with normal ACF is a suspected leftover");
            var cleanupB = await service.CleanupAsync(settings, presets,
                new[] { bDownloading, aged });
            check(cleanupB.DeletedCount == 2 && cleanupB.RemovedBytes == 120
                && cleanupB.ResetAppIds.Count == 0 && cleanupB.ResetFailures.Count == 0
                && !scan.Items.Any(i => i.AppId == "4706891" && i.IsReset),
                "cleanup skips ACF reset when the selected game's state is already clean");

            // 取消勾选「同时复位 ACF 下载状态」时只删缓存，不修改 ACF 也不生成备份
            var gameF = Preset("f", "仅删缓存游戏", "4706898");
            gameF.BuildId = "26236512";
            WriteFile(Path.Combine(downloading, "4706898", "part.bin"), new byte[25]);
            var acfF = Path.Combine(steamapps, "appmanifest_4706898.acf");
            var pendingF = pending.Replace("4706890", "4706898");
            await File.WriteAllTextAsync(acfF, pendingF);
            var scanF = service.Scan(settings, new[] { gameF });
            check(scanF.Items.Count == 2 && scanF.Items[0].AcfNeedsStateRepair,
                "scan marks a dirty ACF even when cleanup will not reset it");
            var cleanupF = await service.CleanupAsync(settings, new[] { gameF }, scanF.Items.Where(i => !i.IsReset).ToList());
            check(cleanupF.DeletedCount == 1 && cleanupF.RemovedBytes == 25 && cleanupF.ResetAppIds.Count == 0
                && !Directory.Exists(Path.Combine(downloading, "4706898"))
                && await File.ReadAllTextAsync(acfF) == pendingF
                && !Directory.Exists(Path.Combine(backups, "4706898")),
                "unchecked ACF reset deletes only the cache and leaves the dirty ACF untouched without backup");

            var only = service.Scan(settings, [gameF]).Items.Single();
            check(only.IsReset && only.Bytes == 0, "ACF reset is available without download directories");
            await File.WriteAllTextAsync(acfF, pendingF + " ");
            var stale = await service.CleanupAsync(settings, [gameF], [only]);
            check(stale.ResetFailures.Count == 1 && await File.ReadAllTextAsync(acfF) == pendingF + " ",
                "a changed ACF is not overwritten after the user reviewed the selection");
            gameF.BuildId = "1";
            var conflict = service.Scan(settings, [gameF]);
            check(conflict.Items.Count == 0 && conflict.Errors.Count == 1, "conflicting build prevents standalone reset");
            gameF.BuildId = "26236512";
            var repaired = await service.CleanupAsync(settings, [gameF], service.Scan(settings, [gameF]).Items);
            check(repaired.DeletedCount == 0 && repaired.ResetAppIds.Count == 1 &&
                service.Scan(settings, [gameF]).Items.Count == 0, "standalone reset preserves files and clears state");
            var clean = SteamManifestUpdateGuard.ReadSnapshot(CleanAcf("4706891"));
            check(!NeedsRepair(clean with { BytesToDownload = "1", BytesDownloaded = "2" }),
                "downloaded bytes above total do not underflow");
            check(SteamDownloadState.Analyze(pendingSnapshot, 1).Conflict != null &&
                SteamDownloadState.Analyze(clean with { TargetBuildId = "bad" }, 100).Conflict != null,
                "shared analyzer refuses conflicting or invalid target versions");
            var calls = new List<string>();
            var restart = new SteamRestartService(TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero,
                () => true, (_, args, _) => calls.Add(args), (_, _, _) => Task.FromResult(true), "steam.exe");
            check(await restart.ExitAsync(null) == null && calls.SequenceEqual(["-shutdown"]),
                "cleanup requests graceful shutdown without relaunch");
            var timeout = new SteamRestartService(TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero,
                () => true, (_, args, _) => calls.Add(args), (_, _, _) => Task.FromResult(false), "steam.exe");
            check((await timeout.ExitAsync(null))?.Status == SteamRestartStatus.ShutdownTimedOut && calls.Count == 2,
                "timeout stops cleanup without killing or restarting Steam");
            aTemp = service.Scan(settings, [gameA]).Items.Single();
            WriteFile(Path.Combine(temp, "4706890", "changed.tmp"), new byte[7]);
            var changed = await service.CleanupAsync(settings, presets, [aTemp]);
            check(changed.Failures.Count == 1 && Directory.Exists(aTemp.Path),
                "changed download contents stop deletion");
            // 只读文件也能清理
            var dScan = service.Scan(settings, new[] { gameE });
            var cleanupE = await service.CleanupAsync(settings, presets, dScan.Items);
            check(cleanupE.DeletedCount == 1 && cleanupE.RemovedBytes == 40
                && !Directory.Exists(Path.Combine(downloading, "4706896")),
                "cleanup removes cache directories containing read-only files");

            // 畸形 ACF 仅跳过复位并保留缓存删除结果
            File.Delete(Path.Combine(steamapps, "appmanifest_4706895.acf"));
            WriteFile(Path.Combine(downloading, "4706895", "again.bin"), new byte[10]);
            var malformedAcf = "this is not valid";
            await File.WriteAllTextAsync(Path.Combine(steamapps, "appmanifest_4706895.acf"), malformedAcf);
            var scanD = service.Scan(settings, new[] { gameD });
            var cleanupD = await service.CleanupAsync(settings, presets, scanD.Items);
            check(cleanupD.DeletedCount == 1 && scanD.Errors.Count == 1 && !scanD.Items.Any(i => i.IsReset)
                && await File.ReadAllTextAsync(Path.Combine(steamapps, "appmanifest_4706895.acf")) == malformedAcf,
                "malformed ACF is left untouched while cache deletion still succeeds");

            // 路径穿越 / 未添加游戏路径即使伪造条目也会被拒绝
            WriteFile(Path.Combine(outside, "keep.txt"), new byte[7]);
            var forgedOutside = aDownloading with { Path = outside };
            var forgedUnknown = aDownloading with { AppId = "9999999", Path = Path.Combine(downloading, "9999999") };
            var cleanupForged = await service.CleanupAsync(settings, presets,
                new[] { forgedOutside, forgedUnknown });
            check(cleanupForged.DeletedCount == 0 && cleanupForged.Failures.Count == 2
                && cleanupForged.Failures.Any(text => text.Contains("路径校验失败"))
                && cleanupForged.Failures.Any(text => text.Contains("不在已保存"))
                && File.Exists(Path.Combine(outside, "keep.txt"))
                && Directory.Exists(Path.Combine(downloading, "9999999")),
                "cleanup rejects forged paths outside the managed app cache roots");

            // 缓存目录内部包含目录联接时拒绝删除，避免跟随链接清理其他位置
            var linkedTarget = Path.Combine(outside, "linked");
            WriteFile(Path.Combine(linkedTarget, "precious.bin"), new byte[55]);
            var linkGame = Preset("link2", "内嵌链接", "4706897");
            WriteFile(Path.Combine(downloading, "4706897", "junk.bin"), new byte[12]);
            CreateJunction(Path.Combine(downloading, "4706897", "link"), linkedTarget);
            var linkScan = service.Scan(settings, new[] { linkGame });
            check(linkScan.Items.Count == 0 && linkScan.Errors.Count == 1 && linkScan.Errors[0].Contains("4706897"),
                "scan skips a cache directory containing a nested reparse point");
            var forgedLinkItem = new SteamDownloadCacheItem(
                linkGame.Id, linkGame.Name, "4706897", SteamDownloadCacheKind.Downloading,
                Path.Combine(downloading, "4706897"), 12, 1, DateTime.UtcNow, false);
            var linkCleanup = await service.CleanupAsync(settings, new[] { linkGame }, new[] { forgedLinkItem });
            check(linkCleanup.DeletedCount == 0 && linkCleanup.Failures.Count == 1
                && File.Exists(Path.Combine(linkedTarget, "precious.bin"))
                && File.Exists(Path.Combine(downloading, "4706897", "junk.bin")),
                "cleanup refuses a cache directory containing a nested reparse point and keeps linked data intact");

            // 重复清理同一项应给出提示而不是报错
            var repeat = await service.CleanupAsync(settings, presets,
                new[] { aDownloading with { Path = Path.Combine(downloading, "4706890") } });
            check(repeat.DeletedCount == 0 && repeat.Failures.Count == 0
                && repeat.Notices.Any(text => text.Contains("缓存已不存在")),
                "cleaning an already removed cache entry is reported as a notice, not a failure");
        }
        finally
        {
            // 先移除目录联接，避免递归删除时访问外部目录。
            foreach (var junction in new[]
            {
                Path.Combine(downloading, "4706894"),
                Path.Combine(downloading, "4706897", "link"),
            })
            {
                try
                {
                    var attributes = File.GetAttributes(junction);
                    if ((attributes & FileAttributes.ReparsePoint) != 0)
                        Directory.Delete(junction);
                }
                catch { }
            }
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private static CustomManifestPreset Preset(string id, string name, string appId,
        string mode = HomeLaunchModeIds.SteamCn, bool builtIn = false) => new()
    {
        Id = id,
        Name = name,
        AppId = appId,
        HomeLaunchModeId = mode,
        IsBuiltIn = builtIn,
    };

    private static string CleanAcf(string appId, string buildId = "100") => AcfContentBuilder.Build(new AcfParameters(
        appId,
        new[] { new SteamDepotConfig { DepotId = "1", ManifestId = "11" } },
        @"C:\Steam\steam.exe",
        "Game",
        "GameDir",
        buildId,
        "76561198000000000"));

    private static void WriteFile(string path, byte[] content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, content);
    }

    private static void CreateJunction(string link, string target)
    {
        if (Directory.Exists(link)) Directory.Delete(link);
        var startInfo = new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        using var process = Process.Start(startInfo) ?? throw new Exception("无法启动 cmd.exe 创建目录联接");
        process.WaitForExit();
        if (process.ExitCode != 0)
            throw new Exception("创建目录联接失败：" + process.StandardError.ReadToEnd());
    }
}