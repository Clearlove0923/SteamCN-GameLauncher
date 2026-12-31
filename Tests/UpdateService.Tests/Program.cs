using SteamCNGameLauncher;
using SteamCNGameLauncher.Models;
using SteamCNGameLauncher.Services;
using SteamCNGameLauncher.Services.Update;
using System.Text.Json;
using System.Text;
using System.Buffers.Binary;
using System.Text.Json.Nodes;

if (args.Length == 3 && args[0] == "--prepare-session")
{
    var session = await KachinaSessionPackage.CreateAsync(args[1],
        new LauncherUpdateInfo("v3.1.2", "更新功能\n统一更新窗口，支持 CNB / GitHub 来源切换。\n修复问题\n修复检查更新忽略用户首选源。",
            UpdateSourcePolicy.GetManualDownloadUrl("cnb"), "cnb"), args[2]);
    Console.WriteLine("SESSION=" + session);
    return;
}

var checks = 0;
void Check(bool condition, string message)
{
    if (!condition) throw new Exception("FAILED: " + message);
    checks++;
    Console.WriteLine("PASS: " + message);
}

Check(ReleaseVersionComparer.IsNewer("v2.7.0", "v2.6.1 (Release)"),
    "newer stable release is detected");
Check(!ReleaseVersionComparer.IsNewer("v2.6.1", "v2.6.1 (Release)"),
    "same stable release is ignored");
Check(!ReleaseVersionComparer.IsNewer("v2.5.9", "v2.6.1 (Release)"),
    "older stable release is ignored");
Check(ReleaseVersionComparer.IsNewer("v2.7.0-beta.1", "v2.6.1 (Release)"),
    "prerelease with newer core version is detected");
Check(ReleaseVersionComparer.IsNewer("v2.7.0-beta.2", "v2.7.0 (Beta 1)"),
    "newer prerelease sequence is detected");
Check(!ReleaseVersionComparer.IsNewer("v2.7.0-beta.2", "v2.7.0 (Release)"),
    "prerelease never replaces stable release with the same core version");
Check(ReleaseVersionComparer.IsNewer("v2.7.0", "v2.7.0 (Beta 4)"),
    "stable release replaces prerelease with the same core version");

var releases = new[]
{
    new GitHubReleaseInfo { TagName = "v9.0.0", Draft = true, PublishedAt = DateTimeOffset.Parse("2026-09-17") },
    new GitHubReleaseInfo { TagName = "v2.8.0-beta.1", Prerelease = true, PublishedAt = DateTimeOffset.Parse("2026-09-16") },
    new GitHubReleaseInfo { TagName = "v2.7.0", PublishedAt = DateTimeOffset.Parse("2026-09-15") },
};
Check(GitHubReleaseSelector.SelectLatest(releases, includePrerelease: true)?.TagName == "v2.8.0-beta.1",
    "beta channel selects newest non-draft release");
Check(GitHubReleaseSelector.SelectLatest(releases, includePrerelease: false)?.TagName == "v2.7.0",
    "stable channel excludes draft and prerelease releases");
var apiRelease = JsonSerializer.Deserialize<GitHubReleaseInfo>(
    """{"tag_name":"v2.7.1","html_url":"https://github.com/example/repo/releases/tag/v2.7.1","prerelease":false,"published_at":"2026-09-17T00:00:00Z"}""");
Check(apiRelease?.TagName == "v2.7.1" && apiRelease.PublishedAt is not null,
    "GitHub Releases API field names deserialize correctly");

Check(UpdateSourcePolicy.Normalize(null) == UpdateSourceIds.Cnb,
    "CNB is the default update download source");
Check(UpdateSourcePolicy.Normalize("unknown") == UpdateSourceIds.Cnb,
    "unknown persisted update source safely falls back to CNB");
Check(UpdateSourcePolicy.Normalize(UpdateSourceIds.GitHub) == UpdateSourceIds.GitHub,
    "GitHub update source remains selectable");
Check(UpdateSourcePolicy.GetManualDownloadUrl(UpdateSourceIds.Cnb)
        == "https://cnb.cool/SteamCN-GameLauncher/SteamCN-GameLauncher/-/releases/latest",
    "CNB manual fallback opens the configured CNB release page");
Check(UpdateSourcePolicy.GetManualDownloadUrl(UpdateSourceIds.GitHub)
        == "https://github.com/Clearlove0923/SteamCN-GameLauncher/releases/latest",
    "GitHub manual fallback opens the configured GitHub release page");

Check(UpdateSourcePolicy.GetPackageUrl("cnb", "v3.1.2") ==
    "https://cnb.cool/SteamCN-GameLauncher/SteamCN-GameLauncher/-/releases/download/v3.1.2/SteamCN-GameLauncher.Update.3.1.2.exe",
    "CNB package is anonymous HTTPS and pinned to the displayed tag");
Check(UpdateSourcePolicy.GetPackageUrl("github", "v3.2.0-beta.1").EndsWith(
    "/v3.2.0-beta.1/SteamCN-GameLauncher.Update.3.2.0-beta.1.exe"), "prerelease package keeps its complete tag");
foreach (var invalid in new[] { "../../evil", "https://evil.test", "v3.1.2/evil", "v3.1.2?token=x" })
{
    try { UpdateSourcePolicy.GetPackageUrl("cnb", invalid); throw new Exception("accepted unsafe tag"); }
    catch (InvalidDataException) { Check(true, "reject unsafe package tag: " + invalid); }
}

// CNB 公开页面 2026-09-30 数据结构，去除用户信息；额外草稿/预发布条目仅用于固定回归。
var cnbItems = new object[]
{
    new { tag_ref = "refs/tags/v9.0.0", title = "draft", body = "hidden", is_draft = true, is_prerelease = false, published_at = "2026-09-30T20:00:00Z" },
    new { tag_ref = "refs/tags/v3.2.0-beta.1", title = "preview", body = "beta", is_draft = false, is_prerelease = true, published_at = "2026-09-30T19:00:00Z" },
    new { tag_ref = "refs/tags/v3.1.2", title = "SteamCN-GameLauncher v3.1.2", body = "## 更新功能\n- 窗口\n## 修复 Bug\n- 来源", is_draft = false, is_prerelease = false, published_at = "2026-09-29T16:27:08Z" }
};
var pageData = JsonSerializer.Serialize(new { props = new { pageProps = new { initialState = new { slug = new { repo = new { releases = new { list = new { data = new { releases = cnbItems } } } } } } } } });
var html = "<html><a href='/releases/tag/v99.0.0'>untrusted link</a><script type='application/json' id='__NEXT_DATA__'>" + pageData + "</script></html>";
var stable = CnbReleasePageParser.Parse(html, false);
Check(stable.TagName == "v3.1.2", "CNB excludes drafts/prereleases and ignores unrelated HTML links");
Check(stable.Body == "## 更新功能\n- 窗口\n## 修复 Bug\n- 来源", "CNB preserves complete UTF-8 release notes");
Check(CnbReleasePageParser.Parse(html, true).TagName == "v3.2.0-beta.1", "CNB beta option selects public prerelease");
var githubPreview = JsonSerializer.Deserialize<GitHubReleaseInfo>(
    """{"tag_name":"v3.3.1","draft":false,"prerelease":true}""")!;
var cnbPreview = CnbReleasePageParser.Parse(html.Replace("v3.2.0-beta.1", "v3.3.1"), true);
foreach (var preview in new[] { githubPreview, cnbPreview })
{
    Check(preview.Prerelease && !ReleaseVersionComparer.IsNewer(preview.TagName, "v3.3.1 (Beta 1)", preview.Prerelease),
        "numeric preview tag never re-prompts the installed beta");
    Check(!ReleaseVersionComparer.IsNewer(preview.TagName, "v3.3.1 (Release)", preview.Prerelease),
        "numeric preview cannot replace stable with the same version");
    Check(ReleaseVersionComparer.IsNewer(preview.TagName, "v3.3.0 (Release)", preview.Prerelease),
        "newer numeric preview reaches opted-in stable users");
}
Check(ReleaseVersionComparer.IsNewer("v3.3.2", "v3.3.1 (Beta 1)", true),
    "new numeric preview replaces previous beta");
Check(ReleaseVersionComparer.IsNewer("v3.3.1", "v3.3.1 (Beta 1)", false),
    "stable promotion of a numeric preview remains detectable");
Check(!ReleaseVersionComparer.IsNewer("v3.3.1-beta.1", "v3.3.1 (Beta 1)", true)
    && ReleaseVersionComparer.IsNewer("v3.3.1-beta.2", "v3.3.1 (Beta 1)", true),
    "explicit preview sequence is still respected");
try { CnbReleasePageParser.Parse("<html>login required</html>", false); throw new Exception("accepted missing data"); }
catch (InvalidDataException) { Check(true, "missing public page data fails instead of claiming no updates"); }

var work = Path.Combine(Path.GetTempPath(), "SteamCN-UpdateTests-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(work);
string? sessionPath = null;
try
{
    var config = Encoding.UTF8.GetBytes("""{"exeName":"SteamCN-GameLauncher.exe","source":[{"id":"cnb","uri":"old"},{"id":"github","uri":"old"}]}""");
    var theme = Encoding.UTF8.GetBytes("/* fixture theme */ .image { background: none; }");
    var template = Path.Combine(work, "template.exe");
    using (var stream = File.Create(template))
    {
        stream.Write("MZ-test-native-code"u8);
        WriteTlv(stream, "\0CONFIG", config);
        WriteTlv(stream, "\0IMAGE", theme);
    }
    sessionPath = await KachinaSessionPackage.CreateAsync(template,
        new LauncherUpdateInfo("v3.2.0", "新增功能\n修复问题\n<script>not executable</script>", "", "github"), work);
    var sessionBytes = await File.ReadAllBytesAsync(sessionPath);
    var configStart = Encoding.ASCII.GetBytes("MZ-test-native-code!IN\0\0\a\0CONFIG").Length;
    var configSize = checked((int)BinaryPrimitives.ReadUInt32BigEndian(sessionBytes.AsSpan(configStart, 4)));
    var sessionConfig = JsonNode.Parse(sessionBytes.AsSpan(configStart + 4, configSize))!;
    Check(sessionBytes.AsSpan(0, 19).SequenceEqual("MZ-test-native-code"u8), "native updater prefix remains unchanged");
    Check(sessionBytes.AsSpan(sessionBytes.Length - theme.Length).SequenceEqual(theme), "application image/theme remains unchanged");
    Check(sessionConfig["description"]!.GetValue<string>().Contains("新增功能\n修复问题"), "release notes embedded as JSON text, not executable HTML");
    Check(sessionConfig["programFilesPath"]!.GetValue<string>() == work, "temporary updater uses original absolute installation directory");
    Check(sessionConfig["source"]![0]!["uri"]!.GetValue<string>() == UpdateSourcePolicy.GetPackageUrl("cnb", "v3.2.0"), "CNB session source pins displayed version");
    Check(sessionConfig["source"]![1]!["uri"]!.GetValue<string>() == UpdateSourcePolicy.GetPackageUrl("github", "v3.2.0"), "GitHub alternative pins same version");
    using (var stream = new FileStream(template, FileMode.Append)) WriteTlv(stream, "\0INDEX", []);
    try { await KachinaSessionPackage.CreateAsync(template, null); throw new Exception("accepted indexed package"); }
    catch (InvalidDataException) { Check(true, "full installer/indexed package cannot be rewritten as updater template"); }
}
finally
{
    if (sessionPath is not null)
    {
        File.Delete(sessionPath);
        Directory.Delete(Path.GetDirectoryName(sessionPath)!);
    }
    File.Delete(Path.Combine(work, "template.exe"));
    Directory.Delete(work);
}

Check(FFmpegUpdateService.IsNewer("9.10", "9.9") && FFmpegUpdateService.IsNewer("9.1.1", "9.1")
    && !FFmpegUpdateService.IsNewer("9.1.0", "9.1") && !FFmpegUpdateService.IsNewer("8.9", "9.1"),
    "FFmpeg versions compare numerically without downgrades or redundant updates");
var layoutTest = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "layout-" + Guid.NewGuid().ToString("N")));
try
{
    var root = layoutTest.FullName;
    var payload = Directory.CreateDirectory(Path.Combine(root, "app")).FullName;
    Check(InstallationPaths.Resolve(payload) == payload, "standalone app directory keeps its own data");
    var entry = Path.Combine(root, "SteamCN-GameLauncher.exe");
    File.WriteAllText(entry, "entry");
    Check(InstallationPaths.Resolve(payload) == root + Path.DirectorySeparatorChar,
        "installed payload resolves updater and user data at installation root");
    if (args is ["--legacy-layout", var previous, var next])
    {
        foreach (var file in Directory.GetFiles(previous))
        {
            var name = Path.GetFileName(file);
            if (name != "SteamCN-GameLauncher.exe") File.Copy(file, Path.Combine(root, name));
        }
        foreach (var file in Directory.GetFiles(next))
            File.WriteAllText(Path.Combine(payload, Path.GetFileName(file)), "new payload");
    }
    foreach (var name in new[] { "coreclr.dll", "SteamCN-GameLauncher.dll", "SteamCN-GameLauncher.deps.json", "custom.dll" })
    {
        if (!File.Exists(Path.Combine(root, name))) File.WriteAllText(Path.Combine(root, name), "custom");
        File.WriteAllText(Path.Combine(payload, name), "new");
    }
    File.WriteAllText(Path.Combine(root, "LICENSE"), "modified");
    File.WriteAllText(Path.Combine(payload, "LICENSE"), "new");
    LegacyLayout.Clean(payload, error => throw new Exception(error));
    Check(File.ReadAllText(entry) == "entry" && File.ReadAllText(Path.Combine(root, "LICENSE")) == "modified"
        && File.Exists(Path.Combine(root, "custom.dll")), "migration preserves entry, modified and unrecognized files");
    if (args is ["--legacy-layout", _, _])
        Check(Directory.GetFiles(root).Length == 4 && File.Exists(Path.Combine(root, "SteamCN-GameLauncher.update.exe")),
            "only entry, updater, modified license and custom file remain from legacy installation");
}
finally
{
    layoutTest.Delete(recursive: true);
}

var mediaTest = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "ffmpeg-" + Guid.NewGuid().ToString("N")));
var mediaExe = Path.Combine(mediaTest.FullName, "ffmpeg.exe");
var mediaCache = Path.Combine(mediaTest.FullName, "cache.txt");
try
{
    var handler = new FFmpegFixture();
    using var http = new HttpClient(handler);
    var tool = new FFmpegUpdateService(mediaExe, mediaCache, http);
    var missing = await tool.CheckAsync(false, false, default);
    Check(missing.Installed == null && missing.CanInstall && handler.Requests == 1 && !File.Exists(mediaExe),
        "check only never downloads or installs");
    await tool.CheckAsync(false, false, default);
    Check(handler.Requests == 1, "automatic checks reuse the daily result");
    File.SetLastWriteTimeUtc(mediaCache, DateTime.UtcNow.AddDays(-2));
    await tool.CheckAsync(false, false, default);
    Check(handler.Requests == 2, "expired cache triggers another check");
    handler.Version = "9.2/../../bad";
    try { await tool.CheckAsync(true, true, default); throw new Exception("invalid version accepted"); }
    catch (InvalidDataException) { Check(handler.Requests == 3, "invalid upstream metadata rejected before download"); }
    handler.Version = "9.1";
    try { await tool.CheckAsync(true, true, default); throw new Exception("invalid hash accepted"); }
    catch (InvalidDataException) { Check(!File.Exists(mediaExe), "invalid archive hash prevents installation"); }
    using var canceled = new CancellationTokenSource();
    canceled.Cancel();
    try { await tool.CheckAsync(true, true, canceled.Token); throw new Exception("canceled update ran"); }
    catch (OperationCanceledException) { Check(!File.Exists(mediaExe), "canceled check leaves files untouched"); }

    if (args is ["--ffmpeg-archive", var archivePath])
    {
        handler.Archive = archivePath;
        var installed = await tool.CheckAsync(true, true, default);
        Check(installed.Installed == "9.1" && File.Exists(mediaExe), "verified 9.1 archive installs in isolated directory");
        int before = handler.Requests;
        var equal = await tool.CheckAsync(true, true, default);
        Check(!equal.CanInstall && handler.Requests == before + 1, "current version does not re-download");
        handler.Archive = null;
        handler.Version = "9.2";
        try { await tool.CheckAsync(true, true, default); throw new Exception("corrupt upgrade accepted"); }
        catch (InvalidDataException) { Check((await tool.CheckAsync(true, false, default)).Installed == "9.1",
            "failed upgrade retains previous executable"); }
        handler.Offline = true;
        try { await tool.CheckAsync(true, true, default); throw new Exception("offline update succeeded"); }
        catch (HttpRequestException) { Check(File.Exists(mediaExe), "offline check leaves installed tool untouched"); }
    }
    Check(!mediaTest.GetFiles().Any(f => f.Name.StartsWith("ffmpeg.exe.", StringComparison.OrdinalIgnoreCase)),
        "no staged files remain");
}
finally
{
    File.Delete(mediaExe);
    File.Delete(mediaCache);
    mediaTest.Delete();
}

await VerifyHandoffAsync();
await DeltaTests.RunAsync(Check);

async Task VerifyHandoffAsync()
{
    int exits = 0;
    void Exit() => exits++;
    var github = new TaskCompletionSource<UpdateLaunchResult>();
    var pending = UpdateHandoff.CompleteAsync(github.Task, Exit);
    Check(exits == 0 && !pending.IsCompleted, "keep launcher running until updater starts");
    github.SetResult(UpdateLaunchResult.Running);
    Check(await pending == null && exits == 1, "GitHub handoff exits launcher once");

    foreach (var result in new[] { UpdateLaunchResult.Failed("429"), UpdateLaunchResult.Failed("start failed"),
        UpdateLaunchResult.Cancelled, UpdateLaunchResult.Running })
    {
        exits = 0;
        using var cancellation = new CancellationTokenSource();
        var dialog = new TaskCompletionSource();
        bool hidden = false;
        var handoff = UpdateHandoff.CompleteAsync(Task.FromResult(result), Exit,
            dialog.Task, () => hidden = true, cancellation);
        Check(hidden && exits == 0 && !handoff.IsCompleted, "wait for CNB dialog to close");
        dialog.SetResult();
        Check(await handoff == result.Error && exits == (result.Started ? 1 : 0) &&
            !cancellation.IsCancellationRequested, $"CNB handoff {result}");
    }

    foreach (var result in new[] { UpdateLaunchResult.Cancelled, UpdateLaunchResult.Running })
    {
        exits = 0;
        using var cancellation = new CancellationTokenSource();
        var launch = new TaskCompletionSource<UpdateLaunchResult>();
        var handoff = UpdateHandoff.CompleteAsync(launch.Task, Exit, Task.CompletedTask,
            () => throw new Exception("dialog closed twice"), cancellation);
        Check(cancellation.IsCancellationRequested && exits == 0, "dialog dismissal requests cancellation");
        launch.SetResult(result);
        await handoff;
        Check(exits == (result.Started ? 1 : 0), "late cancellation respects actual process start");
    }
}
if (args is ["--delta-release", var previousRoot, var releaseRoot])
    await DeltaTests.VerifyReleaseAsync(Check, previousRoot, releaseRoot);
Console.WriteLine($"All {checks} checks passed.");

static void WriteTlv(Stream stream, string name, byte[] content)
{
    stream.Write("!IN\0"u8);
    var nameBytes = Encoding.UTF8.GetBytes(name);
    Span<byte> size = stackalloc byte[4];
    BinaryPrimitives.WriteUInt16BigEndian(size, (ushort)nameBytes.Length);
    stream.Write(size[..2]);
    stream.Write(nameBytes);
    BinaryPrimitives.WriteUInt32BigEndian(size, (uint)content.Length);
    stream.Write(size);
    stream.Write(content);
}

sealed class FFmpegFixture : HttpMessageHandler
{
    public string Version = "9.1";
    public int Requests;
    public string? Archive;
    public bool Offline;

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        Requests++;
        if (Offline) throw new HttpRequestException("Offline");
        var uri = request.RequestUri!;
        if (uri.Scheme != "https") throw new Exception("Non-HTTPS FFmpeg request");
        HttpContent response = uri.AbsoluteUri switch
        {
            "https://www.gyan.dev/ffmpeg/builds/release-version" => new StringContent(Version),
            var u when u == $"https://www.gyan.dev/ffmpeg/builds/packages/ffmpeg-{Version}-essentials_build.zip.sha256"
                => new StringContent("b9bbbb3acece000cbeec994f856649354e52c773807841e78908374b24d658fd"),
            var u when u == $"https://github.com/GyanD/codexffmpeg/releases/download/{Version}/ffmpeg-{Version}-essentials_build.zip"
                => Archive == null ? new StringContent("invalid") : new StreamContent(File.OpenRead(Archive)),
            _ => throw new Exception("Unexpected URL " + uri)
        };
        return Task.FromResult(new HttpResponseMessage { Content = response });
    }
}
