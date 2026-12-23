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
    var exe = Path.Combine(root.FullName, "YuanShen.exe");
    if (!SupportedGameRegistry.TryMatch(exe, null, out var match)) throw new Exception("match");
    var progress = new Progress<PatchProgress>();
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
    var pending = downloader.PreDownloadAsync(plan, progress, cancel.Token, control);
    if (pending.IsCompleted) throw new Exception("pause");
    cancel.Cancel();
    try { await pending; throw new Exception("cancel"); } catch (OperationCanceledException) { }
    server.Corrupt = true;
    try { await downloader.PreDownloadAsync(plan, progress, default); throw new Exception("corruption"); }
    catch (InvalidDataException) { }
    if (Directory.EnumerateFileSystemEntries(plan.Root).Any()) throw new Exception("cleanup");
    server.Corrupt = false;
    server.Partial = true;
    await downloader.PreDownloadAsync(plan, progress, default);
    if ((await Prepare()).Bytes != 0 || !server.Resumed || File.ReadAllText(Path.Combine(plan.Root, Fixture.Id)) != "abc"
        || Directory.Exists(Path.Combine(root.FullName, "YuanShen_Data")) || !File.ReadAllText(ini).EndsWith("7.3.0"))
        throw new Exception("cache");
    Console.WriteLine("Pre-download tests passed");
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
    const string Hash = "900150983cd24fb0d6963f7d28e17f72";
    public const string Id = "1234567890abcdef_" + Hash;
    public string Host = "autopatchcn.yuanshen.com";
    public bool Corrupt, Partial, Resumed;
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        string path = request.RequestUri!.AbsolutePath;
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
