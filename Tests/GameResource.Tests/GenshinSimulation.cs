using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SteamCNGameLauncher.Models.Home;
using SteamCNGameLauncher.Services.GameUpdate;
using ZstdSharp;

// Explicit network opt-in. Program creates a fresh throwaway directory and owns cleanup.
// Live payloads are limited to package indexes and the pkg_version patch.
internal sealed class GenshinSimulation : HttpMessageHandler, IProgress<PatchProgress>
{
    private const string Index = "pkg_version", Voice = "Audio_Chinese_pkg_version";
    private readonly Dictionary<Uri, byte[]> samples = [];
    private readonly HttpClient live = new(new HttpClientHandler { AllowAutoRedirect = false });
    private Uri? indexPatch;
    private int liveDownloads, simulatedDownloads;
    private string? last;

    public void Report(PatchProgress value)
    {
        if (last == value.Stage) return;
        last = value.Stage;
        Console.WriteLine($"{value.Stage} ({value.Total})");
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        Uri url = request.RequestUri!;
        if (samples.TryGetValue(url, out var payload))
        {
            Interlocked.Increment(ref simulatedDownloads);
            return Task.FromResult(new HttpResponseMessage { Content = new ByteArrayContent(payload) });
        }
        if (url != indexPatch) throw new InvalidOperationException("Unexpected repair or download outside simulation");
        Interlocked.Increment(ref liveDownloads);
        return live.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) live.Dispose();
        base.Dispose(disposing);
    }

    private static string Hash(byte[] data) => Convert.ToHexString(MD5.HashData(data)).ToLowerInvariant();
    private static void Require(bool ok, string detail)
    {
        if (!ok) throw new InvalidDataException(detail);
    }

    public static async Task RunAsync(DirectoryInfo root, SupportedGameRegistry.Match match, bool cachedIndex, bool rollback)
    {
        Require(root.Parent?.FullName == Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory)
            && Guid.TryParseExact(root.Name, "N", out _) && !root.EnumerateFileSystemInfos().Any(), "Not a clean test directory");
        bool zenless = match.GameId == "zenless-zone-zero";
        string Old = zenless ? "3.3.0" : "7.2.0", Next = zenless ? "3.4.0" : "7.3.0";
        string game = zenless ? "ZenlessZoneZero" : "YuanShen";
        Console.WriteLine($"Isolated {game} {Old} -> {Next}: {root.FullName}");
        using var server = new GenshinSimulation();
        using var client = new HttpClient(server);
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var ct = timeout.Token;
        string PathFor(string name) => InstallManifest.Resolve(root.FullName, name, zenless);
        void Write(string name, byte[] bytes)
        {
            var path = PathFor(name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, bytes);
        }
        string exe = PathFor(game + ".exe");
        string ini = Path.Join(root.FullName, "config.ini");
        string config = $"[General]\r\nchannel=1\r\nsub_channel=1\r\ngame_version={Old}\r\nkeep=unchanged\r\n";
        File.WriteAllText(ini, config, Encoding.UTF8);
        Write(game + ".exe", []);
        Write("Audio_Chinese_pkg_version", []);
        string sentinel = Path.Join(root.FullName, game + "_Data", "Persistent", "keep.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(sentinel)!);
        File.WriteAllText(sentinel, "untouched");

        var check = new GenshinResourceService();
        var version = new Release(new HomeUpdateInfo { Version = Next });
        var source = (await check.CheckAsync(match, exe, version, ct)).Update!;
        Require(source.IsUpdate && source.Current == Old && source.Version == Next, "Version routing");
        var planner = new GenshinPreDownloader(server.live);
        var plan = await planner.PrepareAsync(exe, source, server, ct);
        var install = plan.Install!;
        var dispatch = new GenshinDispatchService(server.live);
        var old = plan with { Source = source with { Version = Old },
            Install = new InstallManifest { ChunkUrl = new Uri(install.ChunkUrl + "&tag=" + Old) } };
        var prior = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var independent = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        async Task ReadLayout(PatchPlan build, Dictionary<string, string> layout, bool seed)
        {
            foreach (string category in new[] { "game", "zh-cn" })
            {
                var (folder, manifest) = await dispatch.RepairManifestAsync(build, category, ct);
                foreach (var entry in manifest.Files.Where(x => x.Type == 0))
                {
                    if (zenless && entry.Path is not (Index or Voice)) continue;
                    layout.Add(entry.Path, entry.Md5);
                    if (!zenless && entry.Path != Index)
                    {
                        Write(entry.Path, Encoding.ASCII.GetBytes(entry.Md5));
                        continue;
                    }
                    Require(entry.Size is > 0 and < 2000000, "Index size");
                    using var output = new MemoryStream();
                    using var decoder = new Decompressor();
                    foreach (var block in entry.Blocks.OrderBy(b => b.Offset))
                    {
                        Require(block.Offset == output.Position && block.Packed is > 0 and < 2000000 &&
                            block.Size > 0 && block.Size <= entry.Size - block.Offset &&
                            System.Text.RegularExpressions.Regex.IsMatch(block.Id, @"^[a-f0-9]{16}_[a-f0-9]{32}\z"), "Index chunk");
                        var bytes = await dispatch.ReadAsync(HttpMethod.Get, new Uri(folder, block.Id), (int)block.Packed, ct);
                        Require(Hash(bytes) == block.PackedMd5, "Compressed index hash");
                        var raw = new byte[block.Size];
                        Require(decoder.Unwrap(bytes, raw) == raw.Length && Hash(raw) == block.Md5, "Old index hash");
                        output.Write(raw);
                    }
                    var data = output.ToArray();
                    Require(data.Length == entry.Size && Hash(data) == entry.Md5, "Official index MD5");
                    Console.WriteLine($"Official {build.Source.Version} {entry.Path}: {data.Length} bytes MD5 {entry.Md5}");
                    if (zenless)
                    {
                        // The full indexes also enumerate chapter files outside the base manifests.
                        using var reader = new StreamReader(new MemoryStream(data));
                        while (reader.ReadLine() is { } line)
                        {
                            if (string.IsNullOrWhiteSpace(line)) continue;
                            var row = JsonSerializer.Deserialize<JsonElement>(line);
                            var name = row.GetProperty("remoteName").GetString()!;
                            var md5 = row.GetProperty("md5").GetString()!;
                            layout.Add(name, md5);
                            if (!seed)
                                Require(install.Targets[name].File.Size == row.GetProperty("fileSize").GetInt64()
                                    && install.Targets[name].File.Md5 == md5, "Target index mismatch: " + name);
                        }
                        if (!seed || entry.Path == Voice) continue;
                    }
                    Write(Index, data);
                }
            }
        }
        await ReadLayout(old, prior, true);
        if (zenless)
        {
            await ReadLayout(plan, independent, false);
            Require(independent.Count == install.Targets.Count &&
                independent.All(x => install.Targets[x.Key].File.Md5 == x.Value), "Incomplete target layout");
            foreach (var (name, hash) in prior)
                if (name != Index) Write(name, Encoding.ASCII.GetBytes(hash));
            Console.WriteLine($"Official diff bytes (before simulation): {plan.Bytes}");
        }
        Console.WriteLine($"Official layout: {prior.Count} old, {install.Targets.Count} new, {install.Removed.Count} obsolete, {plan.Files.Count} blobs");
        var index = install.Targets[Index];
        var patch = plan.Files.Single(x => x.Relative == index.Delta!.Id);
        byte[]? indexSlice = null;
        if (zenless)
        {
            var slice = index.Delta!;
            Require(slice.Length is > 0 and < 2000000, "Index patch length");
            long end = slice.Offset + slice.Length - 1;
            using var request = new HttpRequestMessage(HttpMethod.Get, patch.Url);
            request.Headers.Range = new(slice.Offset, end);
            using var response = await server.live.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            var range = response.Content.Headers.ContentRange;
            Require(response.StatusCode == System.Net.HttpStatusCode.PartialContent && range?.From == slice.Offset
                && range.To == end && range.Length == patch.Size && response.Content.Headers.ContentLength == slice.Length,
                "Expected only the pkg_version patch slice");
            indexSlice = await response.Content.ReadAsByteArrayAsync(ct);
            Require(indexSlice.AsSpan().StartsWith("HDIFF13&"u8), "Index patch format");
            Console.WriteLine($"Official HDIFF13 index patch {slice.Length} bytes at {slice.Offset}");
        }
        Require((zenless || patch.Size is > 0 and < 2000000) && index.Delta!.Original == Index &&
            prior[Index] == index.Delta.OriginalMd5, "Expected an index-only patch");
        server.indexPatch = patch.Url;
        var downloader = new GenshinPreDownloader(client);
        if (cachedIndex)
        {
            // Replay prefetch with the official blob, then let the unmodified planner detect it.
            await downloader.ExecuteAsync(plan with { Source = source with { IsUpdate = false }, Files = [patch],
                Bytes = patch.Size, Install = null }, server, ct);
            var next = await planner.PrepareAsync(exe, source, server, ct);
            Require(next.Bytes == plan.Bytes - patch.Size && next.Files.Count == plan.Files.Count - 1 &&
                next.Files.All(x => x.Relative != patch.Relative), "Cached index was not reused");
            Console.WriteLine($"Production planner skipped {patch.Size} cached bytes");
        }
        var expected = install.Targets.ToDictionary(x => x.Key, x => x.Value.File.Md5);
        var simulated = new List<PatchFile>();
        // Preserve the vendor's mapping of changed files to shared blobs and slice offsets in miniature.
        foreach (var group in install.Targets.Values.Where(x => x.Delta != null).GroupBy(x => x.Delta!.Id))
        {
            if (!zenless && group.Key == patch.Relative) { Require(group.Count() == 1, "Shared index"); continue; }
            using var stream = new MemoryStream();
            foreach (var target in group.OrderBy(x => x.Delta!.Offset))
            {
                var delta = target.Delta!;
                byte[] payload;
                if (target == index) payload = indexSlice!;
                else
                {
                    payload = Encoding.ASCII.GetBytes(target.File.Md5);
                    delta.Original = "";
                    if (target.Mode == 2)
                    {
                        // HDIFF13 literal, 32 output bytes and no old data.
                        payload = [.. "HDIFF13&"u8, 0, 32, 0, 0, 0, 0, 1, 0, 0, 0, 32, 0, 31, .. payload];
                    }
                }
                delta.Offset = stream.Position;
                delta.Length = payload.Length;
                stream.Write(payload);
            }
            var blob = stream.ToArray();
            string md5 = Hash(blob);
            string id = group.Key[..17] + md5;
            foreach (var item in group)
            {
                var delta = item.Delta!;
                delta.Id = id;
                delta.Md5 = md5;
                delta.Size = blob.Length;
            }
            var url = new Uri("https://simulation.invalid/" + id);
            server.samples.Add(url, blob);
            simulated.Add(new(url, id, blob.Length, md5));
        }
        foreach (var entry in install.Targets.Values.Select(x => x.File).Concat(install.Removed.Values))
        {
            if (entry.Path == Index) continue;
            entry.Size = 32;
            entry.Md5 = Hash(Encoding.ASCII.GetBytes(entry.Md5));
        }
        install.Validate(exe);
        if (zenless) Require(simulated.Count == plan.Files.Count, "Missing simulated blob");
        var cached = simulated.Take(simulated.Count / 2).ToArray();
        var preview = plan with { Source = source with { IsUpdate = false }, Files = cached,
            Bytes = cached.Sum(x => x.Size), Install = null };
        await downloader.ExecuteAsync(preview, server, ct);
        Require(File.ReadAllText(ini) == config, "Preview changed version");
        var pending = simulated.Skip(cached.Length).Concat(zenless || cachedIndex ? Array.Empty<PatchFile>() : [patch]).ToArray();
        var reduced = plan with { Files = pending, Bytes = pending.Sum(x => x.Size) };
        Console.WriteLine($"Simulated cache {cached.Length}; pending {pending.Length}");
        if (rollback)
        {
            // Windows allows reads but refuses replacement of the final file in the transaction.
            using (File.Open(ini, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                try
                {
                    await downloader.ExecuteAsync(reduced, server, ct);
                    throw new InvalidDataException("Expected config.ini replacement to fail");
                }
                catch (IOException ex) when (server.last == "正在替换文件，请勿退出" && (ex.HResult & 0xffff) == 32)
                {
                    Console.WriteLine("Injected sharing violation at config.ini");
                }
            }
            foreach (var (name, hash) in prior)
            {
                var bytes = File.ReadAllBytes(PathFor(name));
                Require((name == Index ? Hash(bytes) : Encoding.ASCII.GetString(bytes)) == hash, "Rollback: " + name);
            }
            foreach (var name in expected.Keys.Except(prior.Keys))
                Require(!File.Exists(PathFor(name)), "New file after rollback: " + name);
            Require(File.ReadAllText(ini) == config && File.ReadAllText(sentinel) == "untouched" &&
                !root.EnumerateFileSystemInfos(".steamcn*").Any(), "Rollback state");
            foreach (var file in simulated)
                Require(Hash(File.ReadAllBytes(Path.Join(plan.Root, file.Relative))) == file.Md5, "Rollback cache");
            Console.WriteLine($"Rollback verified {prior.Count} files. Retrying with {simulated.Count} cached blobs");
            reduced = reduced with { Files = [], Bytes = 0 };
        }
        await downloader.ExecuteAsync(reduced, server, ct);
        Require(server.liveDownloads == (zenless ? 0 : 1) && server.simulatedDownloads == simulated.Count, "Download count");
        foreach (var (name, hash) in expected)
        {
            byte[] bytes = File.ReadAllBytes(PathFor(name));
            Require((name == Index ? Hash(bytes) : Encoding.ASCII.GetString(bytes)) == hash, name);
        }
        foreach (string name in install.Removed.Keys) Require(!File.Exists(PathFor(name)), "Not removed: " + name);
        foreach (string name in prior.Keys.Except(expected.Keys)) Require(!File.Exists(PathFor(name)), "Obsolete: " + name);
        Require(File.ReadAllText(ini) == config.Replace(Old, Next) && File.ReadAllText(sentinel) == "untouched", "Config or Persistent");
        Require(!Directory.EnumerateFileSystemEntries(plan.Root).Any() &&
            !root.EnumerateFileSystemInfos(".steamcn*").Any(), "Temporary files left");
        Require(!(await check.CheckAsync(match, exe, version, ct)).NeedsClient, "Post-install check");
        Console.WriteLine($"Verified {install.Removed.Count} removals, config, Persistent, cleanup and version recheck");
        Console.WriteLine($"PASS: {expected.Count} targets; official {Next} index {index.File.Size} bytes MD5 {expected[Index]}; no repair fallback");
    }
}
