using System.Text.Json;
using System.Net.Http.Json;
using System.Security.Cryptography;
using ProtoBuf;
using ZstdSharp;
using SteamCNGameLauncher.Models.Home;
using SteamCNGameLauncher.Services.GameUpdate;
using SteamCNGameLauncher.Services.Home;

var root = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N")));
try
{
    var exe = Path.Combine(root.FullName, (args.Contains("--zzz") || args.FirstOrDefault() == "--simulate-330-340") ? "ZenlessZoneZero.exe" : "YuanShen.exe");
    if (!SupportedGameRegistry.TryMatch(exe, null, out var match)) throw new Exception("match");
    var progress = new Progress<PatchProgress>();
    if (args is ["--core-720-730"])
    {
        await new GenshinCoreUpgrade().RunAsync(match);
        return;
    }
    if (args is ["--simulate-330-340"] or ["--simulate-330-340", "--rollback"]
        or ["--simulate-720-730"] or ["--simulate-720-730", "--cached-index"])
    {
        await GenshinSimulation.RunAsync(root, match, args.Contains("--cached-index"), args.Contains("--rollback"));
        return;
    }
    if (args.Contains("--check-main"))
    {
        using var live = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
        var source = new PatchSource(match, args[1], args[2], true);
        var install = new InstallManifest();
        var blobs = await new GenshinDispatchService(live).ResolveAsync(source,
            ["game", "zh-cn"], progress, default, install);
        if (args is [.., "--compare", var directory])
        {
            foreach (var file in new[] { "pkg_version", "Audio_Chinese_pkg_version" })
            {
                var rows = File.ReadLines(Path.Combine(directory, file)).Where(x => x.Length > 0)
                    .Select(x => JsonSerializer.Deserialize<JsonElement>(x)).ToList();
                var missing = rows.Where(row => !install.Targets.TryGetValue(row.GetProperty("remoteName").GetString()!, out var item)
                    || item.File.Md5 != row.GetProperty("md5").GetString() || item.File.Size != row.GetProperty("fileSize").GetInt64()).ToList();
                Console.WriteLine($"{file}: {rows.Count} entries, {missing.Count} mismatches");
                if (missing.Count > 0) throw new Exception(missing.First().ToString());
            }
        }
        install.Validate(exe);
        var test = new PatchPlan(exe, source, [], 0, "game,zh-cn", install);
        if (args.Contains("--estimate"))
        {
            var old = test with { Source = source with { Version = source.Current },
                Install = new InstallManifest { ChunkUrl = new Uri(install.ChunkUrl + "&tag=" + source.Current) } };
            long unpack = 0, packed = 0;
            foreach (string category in new[] { "game", "zh-cn" })
            {
                var previous = await new GenshinDispatchService(live).RepairManifestAsync(old, category, default);
                unpack += previous.Files.Files.Sum(x => x.Size);
                packed += previous.Files.Files.SelectMany(x => x.Blocks).Sum(x => x.Packed);
            }
            var changed = install.Targets.Values.Where(x => x.Delta != null).ToList();
            var delta = blobs.Values.Sum(x => x.Size);
            var extra = changed.Sum(x => x.File.Size) + changed.Max(x => x.Delta!.Length);
            Console.WriteLine($"unpacked={unpack} packed={packed} patches={delta} extra={extra} peak={(unpack+delta+extra)/1073741824d:F2} GiB");
            return;
        }
        var chunk = await new GenshinDispatchService(live).RepairManifestAsync(test, "game", default);
        Console.WriteLine($"Read-only main: {blobs.Count} blobs, {install.Targets.Count} targets, {chunk.Files.Files.Count} game files");
        return;
    }
    if (args.Contains("--read-manifest"))
    {
        var build = JsonSerializer.Deserialize<JsonElement>(Console.In.ReadToEnd());
        using var live = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
        var files = await new GenshinDispatchService(live).ReadBuildAsync(build, "7.2.0",
            new Uri("https://autopatchcn.yuanshen.com"), ["game", "zh-cn", "ja-jp"], progress, default);
        var probe = files.Values.First();
        using var response = await live.SendAsync(new HttpRequestMessage(HttpMethod.Head, probe.Url),
            HttpCompletionOption.ResponseHeadersRead);
        Console.WriteLine($"CDN HEAD {(int)response.StatusCode}, expected {probe.Size}, returned {response.Content.Headers.ContentLength}");
        Console.WriteLine($"Read-only manifest check: {files.Count} unique files, {files.Values.Sum(x => x.Size)} bytes");
        return;
    }
    File.WriteAllText(exe, "");
    string ini = Path.Combine(root.FullName, "config.ini");
    File.WriteAllText(ini, "channel=1\nsub_channel=1\ngame_version=7.3.0");
    File.WriteAllText(Path.Combine(root.FullName, "Audio_Chinese_pkg_version"), "");
    var service = new GenshinResourceService();
    var info = args.Contains("--fixture") ? HomeContentJson.DeserializeEnvelope(Console.In.ReadToEnd()).Content.UpdateInfo!
        : new HomeUpdateInfo { Version = "7.3.0", PreDownloadVersion = "7.4.0" };
    async Task<ResourceCheck> Check(HomeUpdateInfo update) =>
        await service.CheckAsync(match, exe, new Release(update), default);
    var check = await Check(info);
    if (check.NeedsClient || check.Source?.Version != "7.4.0" ||
        (await Check(info with { PreDownloadVersion = null })).Source != null ||
        (await Check(info with { PreDownloadVersion = "7.2.0" })).Source != null ||
        (await Check(info with { Version = "7.4.0" })) is not { NeedsClient: true, Source: null })
        throw new Exception("routing");
    var server = new Fixture();
    using var client = new HttpClient(server);
    var downloader = new GenshinPreDownloader(client);
    async Task<PatchPlan> Prepare() => await downloader.PrepareAsync(exe, check.Source, progress, default);
    var plan = await Prepare();
    if (plan.Bytes != 3 || plan.Files.Count != 1 || Directory.Exists(plan.Root)) throw new Exception("plan");
    server.Host = "example.org";
    try { await Prepare(); throw new Exception("unsafe CDN"); } catch (InvalidDataException) { }
    server.Host = "autopatchcn.yuanshen.com";
    using var cancel = new CancellationTokenSource();
    var control = new DownloadControl();
    control.Pause();
    var pending = downloader.ExecuteAsync(plan, progress, cancel.Token, control);
    if (pending.IsCompleted) throw new Exception("pause");
    cancel.Cancel();
    try { await pending; throw new Exception("cancel"); } catch (OperationCanceledException) { }
    server.Corrupt = true;
    try { await downloader.ExecuteAsync(plan, progress, default); throw new Exception("corruption"); }
    catch (InvalidDataException) { }
    if (Directory.EnumerateFileSystemEntries(plan.Root).Any()) throw new Exception("cleanup");
    server.Corrupt = false;
    server.Partial = true;
    await downloader.ExecuteAsync(plan, progress, default);
    if ((await Prepare()).Bytes != 0 || !server.Resumed || File.ReadAllText(Path.Combine(plan.Root, Fixture.Id)) != "abc"
        || Directory.Exists(Path.Combine(root.FullName, "YuanShen_Data")) || !File.ReadAllText(ini).EndsWith("7.3.0"))
        throw new Exception("cache");
    Console.WriteLine("Pre-download tests passed");
    var update = (await Check(info with { Version = "7.4.0" })).Update!;
    try { await downloader.PrepareAsync(exe, update, progress, default); throw new Exception("stale main"); }
    catch (InvalidDataException) { }
    server.Main = true;
    var patch = await downloader.PrepareAsync(exe, update, progress, default);
    if (patch.Bytes != 0 || patch.Install == null) throw new Exception("cache reuse");
    foreach (string bad in new[] { "../x", "YuanShen_Data/../x", "YuanShen_Data/x:ads", "config.ini", "YuanShen_Data/con.txt", "YuanShen_Data/Persistent/test" })
    {
        try { InstallManifest.Resolve(root.FullName, bad); throw new Exception("unsafe path"); }
        catch (InvalidDataException) { }
    }
    string pkg = Path.Join(root.FullName, "pkg_version");
    File.WriteAllText(pkg, "old");
    string staging = Directory.CreateDirectory(Path.Join(root.FullName, "test")).FullName;
    string replacement = Path.Join(staging, "replacement");
    File.WriteAllText(replacement, "new");
    try
    {
        GenshinPreDownloader.Commit(root.FullName, staging, [("pkg_version", replacement), ("YuanShen.exe", null)],
            Path.Join(staging, "missing.ini"));
        throw new Exception("commit should fail");
    }
    catch (FileNotFoundException) { }
    if (!File.Exists(exe) || File.ReadAllText(pkg) != "old") throw new Exception("rollback");
    server.CorruptChunk = true;
    try { await downloader.ExecuteAsync(patch, progress, default); throw new Exception("repair should fail"); }
    catch (InvalidDataException) { }
    if (File.ReadAllText(exe) != "" || !File.ReadAllText(ini).EndsWith("7.3.0")) throw new Exception("partial install");
    if (!File.Exists(Path.Join(plan.Root, Fixture.Id))) throw new Exception("removed cache on failure");
    server.CorruptChunk = false;
    await downloader.ExecuteAsync(patch, progress, default);
    if (File.ReadAllText(exe) != "abc" || File.ReadAllText(pkg) != "abc" ||
        File.ReadAllText(ini) != "channel=1\nsub_channel=1\ngame_version=7.4.0" ||
        File.ReadAllText(Path.Join(root.FullName, "Audio_Chinese_pkg_version")) != "abc")
        throw new Exception("installation");
    if (File.Exists(Path.Join(plan.Root, Fixture.Id))) throw new Exception("stale cache");
    Console.WriteLine("Main branch, cache reuse, chunk repair, rollback, path and version tests passed");
    byte[] hdiff = [.. "HDIFF13&"u8, 0, 3, 3, 0, 0, 0, 1, 0, 0, 0, 3, 0, 2, .. "abc"u8];
    var blob = new DiffManifest.Blob { Original = "pkg_version", OriginalSize = 3,
        OriginalMd5 = Fixture.Hash, Id = "fixture", Offset = 1, Length = hdiff.Length };
    File.WriteAllBytes(Path.Join(plan.Root, blob.Id), [0, .. hdiff, 1]);
    string patched = Path.Join(staging, "patched");
    var item = new InstallTarget(new() { Size = 3, Md5 = Fixture.Hash }, blob, 0, "game");
    if (!await GenshinPreDownloader.TryPatchAsync(plan, item, patched, default) || File.ReadAllText(patched) != "abc")
        throw new Exception("HDIFF13");
    using (var compressor = new Compressor())
    {
        byte[] content = Enumerable.Repeat((byte)65, 60).ToArray();
        var packed = compressor.Wrap(content).ToArray();
        byte[] compressedDiff = [.. "HDIFF13&zstd"u8, 0, 60, 3, 0, 0, 0, 2, 0, 0, 0, 60, (byte)packed.Length, 32, 59, .. packed];
        File.WriteAllBytes(Path.Join(plan.Root, blob.Id), [0, .. compressedDiff, 1]);
        blob.Length = compressedDiff.Length;
        if (!await GenshinPreDownloader.TryPatchAsync(plan, item, patched + "2", default) ||
            !File.ReadAllBytes(patched + "2").SequenceEqual(content)) throw new Exception("Zstd HDIFF13");
    }
    Console.WriteLine("HDIFF13 offset and Zstd tests passed");
    File.WriteAllText(ini, "channel=1\nsub_channel=1\ngame_version=7.3.0");
    File.WriteAllText(exe, "old");
    File.WriteAllText(Path.Join(plan.Root, Fixture.Id), "bad");
    server.AllowDownload = true;
    patch = await downloader.PrepareAsync(exe, update, progress, default);
    if (patch.Bytes != 3) throw new Exception("corrupt cache");
    await downloader.ExecuteAsync(patch, progress, default);
    if (File.ReadAllText(exe) != "abc" || !File.ReadAllText(ini).EndsWith("7.4.0")) throw new Exception("main download");
    Console.WriteLine("Main branch fresh download and corrupt cache replacement passed");

    var zzz = Path.Join(root.FullName, "ZenlessZoneZero.exe");
    if (!SupportedGameRegistry.TryMatch(zzz, null, out var nap) || !service.Supports(nap, zzz)
        || service.Supports(match, zzz) || service.Supports(nap, exe)) throw new Exception("game isolation");
    foreach (string bad in new[] { "YuanShen.exe", "YuanShen_Data/x", "ZenlessZoneZero_Data/Persistent/x",
        "ZenlessZoneZero_Data/../x", "LauncherPlugins/x", "config.ini" })
    {
        try { InstallManifest.Resolve(root.FullName, bad, true); throw new Exception("unsafe ZZZ path"); }
        catch (InvalidDataException) { }
    }
    File.WriteAllText(zzz, "old");
    File.WriteAllText(ini, "channel=1\nsub_channel=1\ngame_version=7.3.0");
    File.WriteAllText(pkg, "old");
    server.Zenless = true;
    server.Host = "autopatchcn.juequling.com";
    var napUpdate = await service.CheckAsync(nap, zzz, new Release(new() { Version = "7.4.0" }), default);
    var napPlan = await downloader.PrepareAsync(zzz, napUpdate.Update!, progress, default);
    if (napPlan.Install is not { IsZenless: true } z || z.Targets.Count != 5 || z.Removed.Count != 0 ||
        !z.Targets.ContainsKey(Fixture.Chapter) || !z.Targets.ContainsKey(Fixture.Voice))
        throw new Exception("chapter selection or migration");
    await downloader.ExecuteAsync(napPlan, progress, default);
    if (File.ReadAllText(zzz) != "abc" || File.ReadAllText(Path.Join(root.FullName, Fixture.Chapter)) != "abc"
        || File.ReadAllText(Path.Join(root.FullName, Fixture.Voice)) != "abc" || !File.ReadAllText(ini).EndsWith("7.4.0"))
        throw new Exception("ZZZ installation");
    Console.WriteLine("Zenless chapter migration, voice selection, isolation and installation passed");
}
finally { root.Delete(true); }

sealed class Release(HomeUpdateInfo info) : IHomeContentTransport
{
    public Task<HomeContentEnvelope> FetchAsync(HomeContentRequest request, CancellationToken cancellationToken = default) =>
        Task.FromResult(new HomeContentEnvelope { SchemaVersion = 1, RequestId = request.RequestId,
            ProviderId = request.ProviderId, Content = new HomeContent { UpdateInfo = info } });
}

sealed class Fixture : HttpMessageHandler
{
    public const string Hash = "900150983cd24fb0d6963f7d28e17f72";
    public const string Id = "1234567890abcdef_" + Hash;
    public string Host = "autopatchcn.yuanshen.com";
    public bool AllowDownload, Main, CorruptChunk, Corrupt, Partial, Resumed;
    public bool Zenless;
    public const string Chapter = "ZenlessZoneZero_Data/StreamingAssets/Blocks/194686635.blk";
    public const string Voice = "ZenlessZoneZero_Data/StreamingAssets/Audio/Windows/Full/Cn/10100.pck";
    private HttpResponseMessage Formal(string path)
    {
        static HttpResponseMessage Json(object data) => new() { Content = JsonContent.Create(new { retcode = 0, data }) };
        if (path.EndsWith("getGameBranches"))
            return Json(new { game_branches = new[] { new { game = Zenless
                ? new { id = "x6znKlJ0xK", biz = "nap_cn" } : new { id = "1Z8W5NHUQb", biz = "hk4e_cn" },
                main = new { tag = "7.4.0", diff_tags = new[] { "7.3.0" }, branch = "main", package_id = "fake", password = "fixture" } } } });
        using var compressor = new Compressor();
        var block = compressor.Wrap("abc"u8).ToArray();
        if (path.Contains("/chunks/")) return new() { Content = new ByteArrayContent(CorruptChunk ? [1] : block) };
        bool repair = path.EndsWith("getBuild") || path.Contains("manifest_repair");
        var files = new Dictionary<string, byte[]>();
        string prefix = Zenless ? "pclauncher" : "client_app/sophon";
        string[] categories = Zenless ? ["game", "zh-cn", "500001", "zh-cn-10100", "ja-jp-10100"] : ["game", "zh-cn"];
        var manifests = categories.Select(category =>
        {
            string name = category switch
            {
                "game" => Zenless ? "ZenlessZoneZero.exe" : "YuanShen.exe",
                "500001" => Chapter,
                "zh-cn-10100" => Voice,
                _ => "Audio_Chinese_pkg_version"
            };
            using var stream = new MemoryStream();
            if (repair)
                Serializer.Serialize(stream, new ChunkManifest { Files = [new() { Path = "pkg_version", Size = 3, Md5 = Hash,
                    Blocks = [new() { Id = Id, Md5 = Hash, Size = 3, Packed = block.Length,
                        PackedMd5 = Convert.ToHexString(MD5.HashData(block)) }] }] });
            else
            {
                var manifest = new DiffManifest { Files = [new() { Path = name, Size = 3, Md5 = Hash,
                    Deltas = [new() { Tag = "7.3.0", File = new() { Id = Id, Size = 3, Md5 = Hash, Length = 3 } }] }] };
                if (category == "game") manifest.Files.Add(new() { Path = "pkg_version", Size = 3, Md5 = Hash });
                if (Zenless && category == "game")
                    manifest.Removals.Add(new() { Tag = "7.3.0", Collection = new()
                        { Files = [new() { Path = Chapter, Size = 3, Md5 = Hash }] } });
                Serializer.Serialize(stream, manifest);
            }
            byte[] raw = stream.ToArray();
            string id = "manifest_" + (repair ? "repair" : "patch") + category;
            files[id] = compressor.Wrap(raw).ToArray();
            return new { matching_field = category,
                manifest = new { id, compressed_size = files[id].Length.ToString(), uncompressed_size = raw.Length.ToString(),
                    checksum = Convert.ToHexString(MD5.HashData(raw)) },
                manifest_download = new { url_prefix = $"https://{Host}/{prefix}/manifests/a", encryption = 0 },
                diff_download = new { url_prefix = $"https://{Host}/{prefix}/diffs/a", encryption = 0 },
                chunk_download = new { url_prefix = $"https://{Host}/{prefix}/chunks/a", encryption = 0 } };
        }).ToArray();
        if (path.Contains("/manifests/")) return new() { Content = new ByteArrayContent(files[Path.GetFileName(path)]) };
        if (path.Contains("/diffs/")) return AllowDownload ? new() { Content = new StringContent("abc") }
            : throw new Exception("downloaded cached patch");
        return Json(new { tag = "7.4.0", manifests });
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        string path = request.RequestUri!.AbsolutePath;
        if (Main) return Task.FromResult(Formal(path));
        var row = new { game = new { id = "1Z8W5NHUQb", biz = "hk4e_cn" }, main = new { tag = "7.3.0" },
            pre_download = new { tag = "7.4.0", diff_tags = new[] { "7.3.0" }, branch = "predownload", package_id = "fake", password = "fixture" } };
        using var stream = new MemoryStream();
        Serializer.Serialize(stream, new DiffManifest { Files = [new() { Deltas = [new() { Tag = "7.3.0",
            File = new() { Id = Id, Size = 3, Md5 = Hash } }] }] });
        var raw = stream.ToArray();
        using var compressor = new Compressor();
        var bytes = compressor.Wrap(raw).ToArray();
        var manifests = new[] { "game", "zh-cn" }.Select(x => new { matching_field = x,
            manifest = new { id = "manifest_test", compressed_size = bytes.Length.ToString(), uncompressed_size = raw.Length.ToString(),
                checksum = Convert.ToHexString(MD5.HashData(raw)) },
            manifest_download = new { url_prefix = $"https://{Host}/client_app/sophon/manifests/a", encryption = 0 },
            diff_download = new { url_prefix = $"https://{Host}/client_app/sophon/diffs/a", encryption = 0 } });
        var response = new HttpResponseMessage(System.Net.HttpStatusCode.OK);
        if (path.EndsWith("getGameBranches"))
            response.Content = JsonContent.Create(new { retcode = 0, data = new { game_branches = new[] { row } } });
        else if (path.EndsWith("getPatchBuild") && request.Method == HttpMethod.Post)
            response.Content = JsonContent.Create(new { retcode = 0, data = new { tag = "7.4.0", manifests } });
        else if (path.EndsWith("manifest_test")) response.Content = new ByteArrayContent(bytes);
        else if (!path.EndsWith(Id)) throw new Exception("unexpected request");
        else if (Partial && request.Headers.Range == null)
        {
            response.Content = new StringContent("a");
            response.Content.Headers.ContentLength = null;
        }
        else if (Partial && request.Headers.Range!.Ranges.Single().From == 1)
        {
            response.StatusCode = System.Net.HttpStatusCode.PartialContent;
            response.Content = new StringContent("bc");
            response.Content.Headers.ContentRange = new System.Net.Http.Headers.ContentRangeHeaderValue(1, 2, 3);
            Resumed = true;
        }
        else response.Content = new StringContent(Corrupt ? "bad" : "abc");
        return Task.FromResult(response);
    }
}
