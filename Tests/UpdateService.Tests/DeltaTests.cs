using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using SteamCNGameLauncher.Models;
using SteamCNGameLauncher.Services.Update;
using ZstdSharp;
using static SteamCNGameLauncher.Services.Update.OfflineDelta;

internal static class DeltaTests
{
    private const string From = "3.3.4", To = "3.3.5";
    private static readonly string Full = UpdateSourcePolicy.GetPackageFileName(To);
    private static readonly string Patch = OfflineDelta.Name(From, To);
    private static string Hash(byte[] data) => Convert.ToHexString(SHA256.HashData(data));

    // Read the actual release artifacts through the same HTTP path, never execute the output.
    public static async Task VerifyReleaseAsync(Action<bool, string> check, string previous, string release)
    {
        var info = System.Diagnostics.FileVersionInfo.GetVersionInfo(
            Path.Combine(previous, "app", "SteamCN-GameLauncher.exe"));
        var from = $"{info.FileMajorPart}.{info.FileMinorPart}.{info.FileBuildPart}";
        using var json = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(release, "kachina.metadata.json")));
        var to = json.RootElement.GetProperty("tag_name").GetString()!;
        var name = OfflineDelta.Name(from, to);
        var patch = File.ReadAllBytes(Path.Combine(release, name));
        var sums = File.ReadAllText(Path.Combine(release, "SHA256SUMS.txt"));
        var handler = new Fixture(sums, patch, [], null, to, name);
        using var client = new HttpClient(handler);
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        var file = await KachinaFullPackageDownloader.FetchAsync(client,
            new LauncherUpdateInfo("v" + to, "", "", "cnb"), previous, from, null, default, Console.WriteLine);
        try
        {
            var seconds = elapsed.Elapsed.TotalSeconds;
            using var actual = File.OpenRead(file);
            using var expected = File.OpenRead(Path.Combine(release, UpdateSourcePolicy.GetPackageFileName(to)));
            check(!handler.Invalid && handler.Requests.SequenceEqual(["SHA256SUMS.txt", name])
                && SHA256.HashData(actual).SequenceEqual(SHA256.HashData(expected)),
                $"{from} -> {to}: {patch.Length} bytes instead of {expected.Length}, restored in {seconds:F1}s");
        }
        finally
        {
            File.Delete(file);
            Directory.Delete(Path.GetDirectoryName(file)!);
        }
    }

    public static async Task RunAsync(Action<bool, string> check)
    {
        var dir = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, $"delta-{Guid.NewGuid():N}"));
        try
        {
            var installed = dir.CreateSubdirectory("app");
            var file = Path.Combine(installed.FullName, "runtime.dll");
            byte[] original = Enumerable.Repeat((byte)37, 16384).ToArray();
            File.WriteAllBytes(file, original);
            using var encoder = new Compressor(Level);
            var frame = Compress(encoder, original);
            byte[] full = [1, 2, .. frame, 3, 4];
            var part = new Frame(2, frame.Length, "app/runtime.dll", original.Length, Hash(original));
            var plan = new Plan(1, From, To, full.Length, [part]);
            byte[] Make(Plan recipe, byte first = 1)
            {
                using var buffer = new MemoryStream();
                using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, true))
                {
                    using (var json = zip.CreateEntry("plan.json").Open()) JsonSerializer.Serialize(json, recipe);
                    using var data = zip.CreateEntry("data").Open();
                    data.Write([first, 2, 3, 4]);
                }
                return buffer.ToArray();
            }
            var good = Make(plan);
            async Task Verify(string label, byte[]? patch, bool fallback, bool cancel = false,
                bool badHash = false, bool missing = false, bool brokenFull = false)
            {
                using var cts = new CancellationTokenSource();
                var sums = $"{Hash(full)}  {Full}\n";
                if (patch != null) sums += $"{Hash(badHash ? [] : patch)}  {Patch}\n";
                var handler = new Fixture(sums, missing ? null : patch, brokenFull ? [9] : full,
                    cancel ? cts.Cancel : null);
                using var http = new HttpClient(handler);
                string? path = null;
                try
                {
                    path = await KachinaFullPackageDownloader.FetchAsync(http,
                        new LauncherUpdateInfo("v" + To, "", "", "cnb"), dir.FullName, From, null, cts.Token, _ => { });
                    check(!cancel && !brokenFull && File.ReadAllBytes(path).SequenceEqual(full)
                        && Directory.GetFiles(Path.GetDirectoryName(path)!).Length == 1, label + " verified output");
                }
                catch (OperationCanceledException) when (cancel) { }
                catch (InvalidDataException) when (brokenFull) { }
                finally
                {
                    if (path != null)
                    {
                        File.Delete(path);
                        Directory.Delete(Path.GetDirectoryName(path)!);
                    }
                }
                var expected = new List<string> { "SHA256SUMS.txt" };
                if (patch != null) expected.Add(Patch);
                if (fallback) expected.Add(Full);
                check(handler.Requests.SequenceEqual(expected) && !handler.Invalid, label + " sequential CNB requests");
            }

            async Task RateLimit(string blocked, string? retryAfter, int seconds)
            {
                var clock = new TestClock();
                var gate = new CnbRequestGate(clock);
                var sums = $"{Hash(full)}  {Full}\n";
                if (blocked != Full) sums += $"{Hash(good)}  {Patch}\n";
                var handler = new Fixture(sums, good, full, null)
                    { LimitOnce = blocked, RetryAfter = retryAfter };
                using var http = new HttpClient(handler);
                Task<string> Fetch() => KachinaFullPackageDownloader.FetchAsync(http,
                    new LauncherUpdateInfo("v" + To, "", "", "cnb"), dir.FullName, From, null,
                    default, _ => { }, gate);
                async Task ExpectBlocked(Func<Task> action)
                {
                    try { await action(); throw new Exception("Expected CNB cooldown"); }
                    catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.TooManyRequests)
                    {
                        check(ex.Message.Contains("GitHub") && ex.Message.Contains("429"), "CNB cooldown guidance");
                    }
                }
                await ExpectBlocked(() => Fetch());
                clock.Advance(seconds - 1);
                await ExpectBlocked(() => Fetch());
                await ExpectBlocked(() => gate.GetAsync(http, UpdateSourcePolicy.CnbRepositoryUrl, default, "text/html"));
                string[] expected = blocked == "SHA256SUMS.txt" ? [blocked] : ["SHA256SUMS.txt", blocked];
                check(!handler.Invalid && handler.Requests.SequenceEqual(expected),
                    $"429 on {blocked}: no retries, fallback or extra metadata during {seconds}s cooldown");
                clock.Advance(1);
                var path = await Fetch();
                try
                {
                    check(gate.Notice == null && File.ReadAllBytes(path).SequenceEqual(full) &&
                        handler.Requests.Skip(expected.Length).SequenceEqual(["SHA256SUMS.txt", blocked == Full ? Full : Patch]),
                        "CNB resumes after cooldown");
                }
                finally
                {
                    File.Delete(path);
                    Directory.Delete(Path.GetDirectoryName(path)!);
                }
            }
            await RateLimit(Patch, "300", 300);
            await RateLimit(Full, "Thu, 31 Dec 2026 00:01:30 GMT", 90);
            await RateLimit("SHA256SUMS.txt", null, 60);
            await RateLimit(Patch, "invalid", 60);
            await RateLimit(Patch, "0", 60);
            await Verify("delta only", good, false);
            await Verify("legacy checksums", null, true);
            await Verify("patch missing", good, true, missing: true);
            await Verify("ZIP integrity", good, true, badHash: true);
            await Verify("malformed ZIP", [0], true);
            await Verify("wrong base", Make(plan with { From = "3.3.1" }), true);
            await Verify("wrong target", Make(plan with { To = "9.9.9" }), true);
            await Verify("traversal", Make(plan with { Frames = [part with { Path = "app/../app/runtime.dll" }] }), true);
            await Verify("user directory", Make(plan with { Frames = [part with { Path = "GameTime/user" }] }), true);
            await Verify("bad reconstructed EXE", Make(plan, 7), true);
            await Verify("cancel stops fallback", good, false, cancel: true);
            await Verify("both corrupt", Make(plan, 7), true, brokenFull: true);
            original[0]++;
            File.WriteAllBytes(file, original);
            await Verify("modified installation", good, true);
            check(File.ReadAllBytes(file).SequenceEqual(original), "never overwrite local files while reconstructing");
            File.Delete(file);
            await Verify("missing dependency", good, true);
        }
        finally { dir.Delete(true); }
    }

    private sealed class TestClock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 12, 31, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(int seconds) => _now = _now.AddSeconds(seconds);
    }

    private sealed class Fixture(string sums, byte[]? patch, byte[] full, Action? cancel,
        string target = To, string? patchName = null) : HttpMessageHandler
    {
        public readonly List<string> Requests = new();
        public bool Invalid;
        public string? LimitOnce, RetryAfter;
        private int active;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var uri = request.RequestUri!;
            var file = uri.Segments[^1];
            Requests.Add(file);
            if (Interlocked.Increment(ref active) != 1 || request.Method != HttpMethod.Get ||
                request.Headers.Range != null || !uri.AbsoluteUri.StartsWith(
                    UpdateSourcePolicy.CnbRepositoryUrl + "/-/releases/download/v" + target + "/"))
                Invalid = true;
            try
            {
                await Task.Yield();
                if (file == LimitOnce)
                {
                    LimitOnce = null;
                    var limited = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                    if (RetryAfter != null) limited.Headers.TryAddWithoutValidation("Retry-After", RetryAfter);
                    return limited;
                }
                var isPatch = file == (patchName ?? Patch);
                if (isPatch) cancel?.Invoke();
                token.ThrowIfCancellationRequested();
                if (isPatch && patch == null) return new(HttpStatusCode.NotFound);
                return new(HttpStatusCode.OK)
                {
                    Content = file == "SHA256SUMS.txt" ? new StringContent(sums)
                        : new ByteArrayContent(isPatch ? patch! : full)
                };
            }
            finally { Interlocked.Decrement(ref active); }
        }
    }
}
