using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using SteamCNGameLauncher.Models.Home;
using SteamCNGameLauncher.Services.GameUpdate;
using ZstdSharp;

// Explicit live test, never accepts a user-supplied path and never starts a game or launcher.
internal sealed class GenshinCoreUpgrade : IProgress<PatchProgress>
{
    const string Old = "7.2.0", Next = "7.3.0";
    const long GiB = 1L << 30;
    readonly string root = Path.Join(AppContext.BaseDirectory, "Isolated-720-730");
    readonly string log = Path.Join(AppContext.BaseDirectory, "core-upgrade.log");
    readonly Stopwatch timer = Stopwatch.StartNew();
    long network, complete, last;
    string? stage;
    int repaired;

    void Log(string message)
    {
        string text = $"{DateTimeOffset.Now:O} {message}";
        File.AppendAllText(log, text + Environment.NewLine);
        Console.WriteLine(text);
    }

    public void Report(PatchProgress p)
    {
        if (p.Stage == "正在修复游戏文件") repaired++;
        if (stage == p.Stage && timer.ElapsedMilliseconds - last < 30000) return;
        stage = p.Stage;
        last = timer.ElapsedMilliseconds;
        Log($"{stage} {p.Done}/{p.Total}");
    }

    static void Check(bool value, string error)
    {
        if (!value) throw new InvalidDataException(error);
    }

    static bool Hash(byte[] bytes, int count, string md5) =>
        Convert.ToHexString(MD5.HashData(bytes.AsSpan(0, count))).Equals(md5, StringComparison.OrdinalIgnoreCase);

    static async Task<bool> Matches(string path, ChunkManifest.Entry f)
    {
        if (!File.Exists(path)) return false;
        await using var file = File.OpenRead(path);
        return file.Length == f.Size && Convert.ToHexString(await MD5.HashDataAsync(file))
            .Equals(f.Md5, StringComparison.OrdinalIgnoreCase);
    }

    async Task Fetch(HttpClient http, Uri url, ChunkManifest.Block b, byte[] packed, byte[] plain, Decompressor z)
    {
        for (int retry = 0; ; retry++)
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
                using var res = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                res.EnsureSuccessStatusCode();
                using var stream = await res.Content.ReadAsStreamAsync(timeout.Token);
                int n = await stream.ReadAtLeastAsync(packed.AsMemory(0, (int)b.Packed + 1), (int)b.Packed + 1, false, timeout.Token);
                Check(n == b.Packed && Hash(packed, n, b.PackedMd5), "Compressed chunk failed");
                Check(z.Unwrap(packed.AsSpan(0, n), plain.AsSpan(0, (int)b.Size)) == b.Size &&
                    Hash(plain, (int)b.Size, b.Md5), "Raw chunk failed");
                Interlocked.Add(ref network, n);
                return;
            }
            catch (Exception e) when (retry < 4 && e is HttpRequestException or OperationCanceledException or IOException or InvalidDataException)
            {
                await Task.Delay(1000 << retry);
            }
        }
    }

    async Task Download(HttpClient http, List<(Uri Folder, ChunkManifest.Entry File)> files)
    {
        var size = files.Sum(x => x.File.Size);
        int index = -1, count = 0;
        object sync = new();
        async Task Worker()
        {
            byte[] packed = new byte[8 * 1024 * 1024 + 1], plain = new byte[8 * 1024 * 1024];
            using var decoder = new Decompressor();
            while (true)
            {
                var i = Interlocked.Increment(ref index);
                if (i >= files.Count) return;
                var (folder, f) = files[i];
                var path = InstallManifest.Resolve(root, f.Path);
                if (!await Matches(path, f))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    var part = Path.Join(root, f.Md5 + ".partial");
                    await using (var output = new FileStream(part, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, true))
                    {
                        long pos = 0;
                        foreach (var b in f.Blocks.OrderBy(b => b.Offset))
                        {
                            Check(b.Offset == pos && b.Size > 0 && b.Size <= plain.Length && b.Packed > 0 && b.Packed < packed.Length &&
                                b.Size <= f.Size - pos && Regex.IsMatch(b.Id, @"^[0-9a-f]{16}_[0-9a-f]{32}\z"), "Chunk geometry");
                            var data = plain.AsMemory(0, (int)b.Size);
                            if (output.Length >= pos + b.Size)
                            {
                                await output.ReadExactlyAsync(data);
                                if (Hash(plain, data.Length, b.Md5)) { pos += b.Size; continue; }
                                output.Position = pos;
                            }
                            await Fetch(http, new Uri(folder, b.Id), b, packed, plain, decoder);
                            await output.WriteAsync(data);
                            pos += b.Size;
                        }
                        Check(pos == f.Size, "Incomplete chunk list");
                        output.SetLength(pos);
                    }
                    Check(await Matches(part, f), "Failed 7.2.0 verification: " + f.Path);
                    File.Move(part, path, true);
                }
                lock (sync)
                {
                    complete += f.Size;
                    count++;
                    if (count == 1 || count == files.Count || timer.ElapsedMilliseconds - last >= 30000)
                    {
                        last = timer.ElapsedMilliseconds;
                        long free = new DriveInfo(Path.GetPathRoot(root)!).AvailableFreeSpace;
                        Log($"7.2.0 {count}/{files.Count} verified {complete/(double)GiB:F2}/{size/(double)GiB:F2} GiB, session {network/(double)GiB:F2} GiB {network/1048576d/timer.Elapsed.TotalSeconds:F2} MiB/s, free {free/(double)GiB:F1} GiB");
                        Check(free > 12 * GiB, "Low disk space");
                    }
                }
            }
        }
        await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => Worker()));
    }

    public async Task RunAsync(SupportedGameRegistry.Match match)
    {
        string marker = Path.Join(root, ".isolated-test");
        for (var d = new DirectoryInfo(root); d != null; d = d.Parent)
            Check(!d.Exists || !d.Attributes.HasFlag(FileAttributes.ReparsePoint), "Linked test directory");
        if (!Directory.Exists(root))
        {
            Directory.CreateDirectory(root);
            File.WriteAllText(marker, "GameResource.Tests 720-730");
        }
        Check(File.ReadAllText(marker) == "GameResource.Tests 720-730", "Not an isolated test");
        using var gate = new FileStream(Path.Join(AppContext.BaseDirectory, "core-test.lock"), FileMode.CreateNew,
            FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
        Log("Starting isolated official Windows CN core files only, 7.2.0 -> 7.3.0");
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
        var engine = new GenshinPreDownloader(http);
        var dispatch = new GenshinDispatchService(http);
        var source = new PatchSource(match, Old, Next, true);
        var install = new InstallManifest();
        var blobs = await dispatch.ResolveAsync(source, ["game", "zh-cn"], this, default, install);
        var exe = InstallManifest.Resolve(root, "YuanShen.exe");
        var test = new PatchPlan(exe, source, [], 0, "game,zh-cn", install);
        var old = test with { Source = source with { Version = Old },
            Install = new InstallManifest { ChunkUrl = new Uri(install.ChunkUrl + "&tag=" + Old) } };
        var files = new List<(Uri Folder, ChunkManifest.Entry File)>();
        var targets = new Dictionary<string, ChunkManifest.Entry>(StringComparer.OrdinalIgnoreCase);
        foreach (var category in new[] { "game", "zh-cn" })
        {
            var previous = await dispatch.RepairManifestAsync(old, category, default);
            files.AddRange(previous.Files.Files.Where(f => f.Type == 0).Select(f => (previous.Folder, f)));
            var current = await dispatch.RepairManifestAsync(test, category, default);
            foreach (var f in current.Files.Files.Where(x => x.Type == 0)) targets.Add(f.Path, f);
        }
        Check(targets.Count == install.Targets.Count && targets.All(x => install.Targets.TryGetValue(x.Key, out var item)
            && item.File.Size == x.Value.Size && item.File.Md5 == x.Value.Md5), "Independent manifests disagree");
        Check(files.Select(x => x.File.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count() == files.Count, "Duplicate old file");
        // Restrict the online test to binaries and package indexes. Exclude shared blobs
        // containing anything outside the selected file set.
        static bool Core(string name) => name is "pkg_version" or "Audio_Chinese_pkg_version"
            or "YuanShen.exe" or "HoYoKProtect.sys" or "rtlbase.dll" or "mhypbase.dll"
            || name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase);
        var allowed = install.Targets.Values.Where(t => t.Delta != null).GroupBy(t => t.Delta!.Id)
            .Where(g => g.All(t => Core(t.File.Path) && (t.Delta!.Original == "" || Core(t.Delta.Original))))
            .Select(g => g.Key).ToHashSet();
        foreach (var (name, item) in install.Targets)
            if (!Core(name)) targets.Remove(name);
        Log("Selected: " + string.Join(", ", targets.Keys.Take(12)));
        Check(targets.ContainsKey("YuanShen.exe") && targets.ContainsKey("pkg_version"), "Missing core");
        files.RemoveAll(x => !targets.ContainsKey(x.File.Path));
        void Limit(InstallManifest scope)
        {
            foreach (string key in scope.Targets.Keys.ToArray())
                if (!targets.ContainsKey(key)) scope.Targets.Remove(key);
                else if (scope.Targets[key].Delta is { } d && !allowed.Contains(d.Id))
                {
                    // Fetch these binary/index files via the production repair path instead of a mixed blob.
                    scope.Targets[key] = scope.Targets[key] with { Delta = null };
                }
            scope.Removed.Clear();
            scope.Validate(exe);
        }
        Limit(install);
        var changed = install.Targets.Values.Where(x => x.Delta != null).ToList();
        var delta = blobs.Values.Where(x => allowed.Contains(x.Relative)).Sum(x => x.Size);
        long extra = changed.Sum(x => x.File.Size) + changed.Max(x => x.Delta!.Length);
        var ini = Path.Join(root, "config.ini");
        var check = new GenshinResourceService();
        var release = new Release(new HomeUpdateInfo { Version = Next });
        if (!File.Exists(ini) || GenshinResourceService.ReadLocal(exe, match).ToString() == Old)
        {
            long remaining = files.Sum(x => Math.Max(0, x.File.Size - (new FileInfo(InstallManifest.Resolve(root, x.File.Path)) is { Exists: true } info ? info.Length : 0)));
            Check(new DriveInfo(Path.GetPathRoot(root)!).AvailableFreeSpace > remaining + delta + extra + 10 * GiB, "Insufficient free space");
            Log($"Old {files.Count} core files, {files.Sum(x => x.File.Size)} bytes; {allowed.Count} diffs {delta} bytes; stage {extra} bytes");
            await Download(http, files.OrderByDescending(x => x.File.Size).ToList());
            if (!File.Exists(ini)) File.WriteAllText(ini, "[General]\r\nchannel=1\r\nsub_channel=1\r\ngame_version=7.2.0\r\n");
            var update = (await check.CheckAsync(match, exe, release, default)).Update!;
            Check(update == source, "Update detection failed");
            var plan = await engine.PrepareAsync(exe, update, this, default);
            Limit(plan.Install!);
            var selected = plan.Files.Where(x => allowed.Contains(x.Relative)).ToList();
            plan = plan with { Files = selected, Bytes = selected.Sum(x => x.Size) };
            Log($"Production plan {plan.Files.Count} downloads, {plan.Bytes} bytes; install {plan.Install!.Space} bytes");
            await engine.ExecuteAsync(plan, this, default);
            Log($"Installer completed; repair events {repaired}");
        }
        Check(GenshinResourceService.ReadLocal(exe, match).ToString() == Next &&
            !(await check.CheckAsync(match, exe, release, default)).NeedsClient, "Version incorrect");
        int verified = 0;
        foreach (var f in targets.Values)
        {
            Check(await Matches(InstallManifest.Resolve(root, f.Path), f), "Final MD5 failed: " + f.Path);
            Report(new("Independent 7.3.0 verification", ++verified, targets.Count));
        }
        foreach (var name in files.Select(x => x.File.Path).Except(targets.Keys))
            Check(!File.Exists(InstallManifest.Resolve(root, name)), "Obsolete file: " + name);
        Check(!Directory.EnumerateFileSystemEntries(test.Root).Any() && !Directory.EnumerateFileSystemEntries(root, ".steamcn*").Any(), "Install residue");
        Log($"PASS core only 7.3.0: {verified} verified, {targets.Values.Sum(f => f.Size)} bytes; config.ini OK; obsolete files removed; no cache residue");
    }
}
