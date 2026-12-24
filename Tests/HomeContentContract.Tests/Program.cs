using System.Text.Json;
using SteamCNGameLauncher.Models;
using SteamCNGameLauncher.Models.Home;
using SteamCNGameLauncher.Services.Home;

var checks = 0;
void Check(bool condition, string message)
{
    if (!condition) throw new Exception("FAILED: " + message);
    checks++;
    Console.WriteLine("PASS: " + message);
}

var samplePath = Path.Combine(AppContext.BaseDirectory, "home-content-v1.json");
var envelope = HomeContentJson.DeserializeEnvelope(File.ReadAllText(samplePath));
Check(envelope.SchemaVersion == 1 && envelope.ProviderId == "hoyoplay-json",
    "Python envelope metadata deserializes");
Check(envelope.Content.Background?.VideoUrl?.EndsWith(".mp4", StringComparison.Ordinal) == true,
    "background animation URL deserializes");
Check(envelope.Content.Background?.Variants.Select(item => item.Id).SequenceEqual(
        ["animation-a", "animation-b"]) == true,
    "Python video variants deserialize without losing their stable IDs");
var pythonVariants = HomeContentJson.DeserializeEnvelope(File.ReadAllText(
    Path.Combine(AppContext.BaseDirectory, "hoyoplay-video-variants-envelope.json")));
Check(pythonVariants.Content.Background?.Variants.Select(item => item.Id).SequenceEqual(
        ["3citmgCMOP", "d7eCRqQwNc"]) == true
      && pythonVariants.Content.Background?.Variants.All(item => item.VideoUrl.EndsWith(".webm")) == true,
    "actual Python Pydantic output deserializes as two video-only Genshin variants");
var nteLocalBackground = HomeContentJson.DeserializeEnvelope(File.ReadAllText(
    Path.Combine(AppContext.BaseDirectory, "nte-local-background-envelope.json")));
Check(nteLocalBackground.ProviderId == "perfect-world"
      && nteLocalBackground.Content.Background?.LocalPath?.EndsWith(@"bgimgs\bg.mp4", StringComparison.OrdinalIgnoreCase) == true
      && nteLocalBackground.Content.Background?.ImageUrl?.EndsWith(@"bgimgs\bg_0.png", StringComparison.OrdinalIgnoreCase) == true,
    "Python NTE local video and poster paths deserialize through the shared contract");
var backdrop = HomeBackdropCoordinator.Instance;
HomeBackdropState? publishedBackdrop = null;
void OnBackdropChanged(HomeBackdropState state) => publishedBackdrop = state;
backdrop.Changed += OnBackdropChanged;
var firstOwner = Guid.NewGuid();
var secondOwner = Guid.NewGuid();
backdrop.Show(firstOwner, envelope.Content.Background, playAnimation: true);
Check(publishedBackdrop is { IsActive: true, PlayAnimation: true, ForceBlack: false }
      && publishedBackdrop.Background?.VideoUrl == envelope.Content.Background?.VideoUrl,
    "home page publishes source-agnostic background state to the window layer");
backdrop.Hold(firstOwner);
Check(publishedBackdrop is { IsHolding: true, IsActive: true }
      && publishedBackdrop.Background?.VideoUrl == envelope.Content.Background?.VideoUrl,
    "game switch holds the current backdrop until the next game is ready");
backdrop.Show(firstOwner, null, playAnimation: false);
Check(publishedBackdrop is { IsHolding: false, IsActive: true, Background: null },
    "a game without adapted media releases the hold and selects the appearance fallback");
backdrop.Show(secondOwner, envelope.Content.Background, playAnimation: true);
backdrop.Clear(firstOwner);
Check(publishedBackdrop is { IsActive: true },
    "late unload from the previous home page cannot clear the newly selected game");
backdrop.Clear(secondOwner);
Check(publishedBackdrop == HomeBackdropState.Inactive,
    "leaving home clears window-level playback state");
backdrop.Changed -= OnBackdropChanged;

var localVideoPath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "ImageCache", "launcher.mp4"));
var localVideoBackground = new HomeBackground { LocalPath = localVideoPath };
var localVideoKey = new Uri(localVideoPath).AbsoluteUri;
Check(HomeVideoIdentity.Create(localVideoBackground) == localVideoKey
      && HomeVideoIdentity.Matches(localVideoBackground, localVideoKey),
    "local-only provider video keeps a stable identity after compatibility preflight");
var remoteVideoBackground = new HomeBackground
{
    VideoUrl = "https://cdn.example.test/background.mp4",
    LocalPath = localVideoPath
};
Check(HomeVideoIdentity.Create(remoteVideoBackground) == remoteVideoBackground.VideoUrl
      && HomeVideoIdentity.Matches(remoteVideoBackground, remoteVideoBackground.VideoUrl),
    "remote URL remains the stable identity after its cached local path changes");

var appearance = JsonSerializer.Deserialize<AppearanceSettings>("{}")!;
Check(appearance.VideoMode == HomeVideoMode.Auto, "legacy profiles default to automatic rendering");
appearance.VideoMode = HomeVideoMode.Quality;
appearance.InitializePerPageSettings();
appearance.UsePerPageSettings = true;
var home = appearance.GetEffective(AppearancePageIds.Home);
Check(home.VideoMode == HomeVideoMode.Quality, "per-page profiles inherit video quality");
home.VideoMode = HomeVideoMode.Performance;
var savedAppearance = JsonSerializer.Deserialize<AppearanceSettings>(JsonSerializer.Serialize(appearance))!;
Check(savedAppearance.GetEffective(AppearancePageIds.Home).VideoMode == HomeVideoMode.Performance
    && savedAppearance.VideoMode == HomeVideoMode.Quality, "home mode persists separately from global mode");
home.VideoMode = (HomeVideoMode)99;
home.Normalize();
Check(home.VideoMode == HomeVideoMode.Auto, "unknown modes reset to automatic");
var policy = new HomeVideoRenderPolicy();
Check(policy.Select(1920, 1080, 2, HomeVideoMode.Auto) == new VideoOutput(3840, 2160, true),
    "automatic mode accounts for DPI");
Check(policy.Select(3440, 1440, 2, HomeVideoMode.Quality) == new VideoOutput(3840, 1607, true),
    "ultrawide display preserves aspect ratio within 4K");
Check(policy.Select(2560, 1440, 1.5, HomeVideoMode.Performance) == new VideoOutput(1920, 1080, false),
    "performance mode caps physical pixels at 1080p");
Check(policy.Select(800, 450, 1, HomeVideoMode.Performance) == new VideoOutput(800, 450, false),
    "small windows do not allocate a full HD surface");
var full = policy.Select(1920, 1080, 1, HomeVideoMode.Auto);
Check(!policy.Observe(24, 24, 0) && !policy.Observe(24, 24, 0) && !policy.Observe(0, 1, 1),
    "native 24 fps and unavailable frame rates do not trigger downscaling");
Check(!policy.Observe(60, 30, 0) && !policy.Observe(60, 60, 0)
    && !policy.Observe(60, 30, 0) && policy.Observe(60, 30, 0)
    && policy.Select(1920, 1080, 1, HomeVideoMode.Auto) == new VideoOutput(1440, 810, false),
    "only consecutive slow windows lower the resolution");
Check(Enumerable.Range(0, 4).All(_ => !policy.Observe(30, 30, 0)) && policy.Observe(30, 30, 0)
    && policy.Select(1920, 1080, 1, HomeVideoMode.Auto) == full, "sustained recovery restores full quality");
policy.Select(1920, 1080, 1, HomeVideoMode.Quality);
Check(!policy.Observe(60, 10, 1) && !policy.Observe(60, 10, 1), "quality mode stays fixed");

Check(HomeVideoMetrics.ParseRate("  Stream #0:0(eng): Video: vp9, 1920x1080, 30 fps, 30 tbr, 1k tbn") == 30
    && HomeVideoMetrics.ParseRate("  Stream #0:0: Video: vp9, 60 fps, 60 tbr") == 60,
    "use container video fps for 30 and 60 fps WebM");
Check(HomeVideoMetrics.ParseRate("  Stream #0:0: Video: vp9, 29.97 fps, 30 tbr") == 29.97
    && HomeVideoMetrics.ParseRate("  Stream #0:0: Video: vp9, 15 fps, 30 tbr") == 15,
    "retain fractional and genuine low frame rates");
Check(HomeVideoMetrics.ParseRate("title: 60 fps\nStream #0:0: Audio: 30 fps\nStream #0:1: Video: vp9, 60 tbr") == 0,
    "do not guess rates from tags, audio or time base");
var duration = TimeSpan.FromSeconds(12);
Check(HomeVideoLoop.ShouldPrepare(duration, TimeSpan.FromSeconds(1))
    && !HomeVideoLoop.ShouldPrepare(duration, TimeSpan.FromSeconds(2))
    && !HomeVideoLoop.ShouldPrepare(TimeSpan.Zero, TimeSpan.FromSeconds(1))
    && !HomeVideoLoop.ShouldPrepare(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(1)),
    "preload only close to the end of long enough videos");
Check(!HomeVideoLoop.ShouldPrepare(duration, TimeSpan.FromMilliseconds(180))
    && HomeVideoLoop.ShouldStart(TimeSpan.FromMilliseconds(180))
    && !HomeVideoLoop.ShouldStart(TimeSpan.FromMilliseconds(201))
    && !HomeVideoLoop.ShouldStart(TimeSpan.Zero), "late preload falls back and standby starts before the loop stall");
var metrics = new HomeVideoMetrics(1);
metrics.Record(1 + System.Diagnostics.Stopwatch.Frequency * 108 / 1000, 30, true, 52, 8, 42, 1);
Check(metrics.EstimatedMissed == 2 && metrics.Late == 1 && metrics.MaxLoopGap > 107
    && metrics.MaxDraw == 8 && metrics.MaxQueue == 52 && metrics.MaxCallbackGap == 42 && metrics.Merged == 1,
    "108 ms loop stall reports two estimated missed intervals and separate timing stages");
var batch = new HomeVideoMetrics(1);
long stamp = 1;
for (int i = 1; i <= 100; i++)
{
    stamp += System.Diagnostics.Stopwatch.Frequency * i / 1000;
    batch.Record(stamp, 0, false, 1, 2, 3, 0, 4, 5);
}
Check(Math.Abs(batch.Percentile(.95) - 95) < .01 && Math.Abs(batch.Percentile(.99) - 99) < .01
    && batch.MaxCopy == 4 && batch.MaxPresent == 5 && batch.MaxDraw == 2,
    "batched frame timestamps retain P95/P99 and separate copy, draw and present timings");
var unknown = new HomeVideoMetrics(1);
unknown.Record(1 + System.Diagnostics.Stopwatch.Frequency, 0, false, 0, 0, 0, 0);
Check(unknown.Late == 0 && unknown.EstimatedMissed == 0 && unknown.MaxGap == 1000,
    "without fps only record the actual gap");
var frames = new HomeVideoFrameQueue();
Check(frames.TryQueue() && !frames.TryQueue(), "coalesce frames while waiting for the renderer");
Check(frames.BeginCopy().Merged == 1, "count coalesced callbacks separately from estimated missed frames");
Check(frames.TryQueue() && !frames.TryQueue(), "accept one more frame while the renderer copies the current frame");
var replacement = new HomeVideoFrameQueue();
Check(replacement.TryQueue(), "a new player can queue immediately in a reused slot");
frames.Release();
Check(!replacement.TryQueue(), "old player callbacks cannot unlock the replacement queue");

var readiness = new HomeVideoReadinessGate();
var warmupStarted = DateTimeOffset.Parse("2026-10-08T00:00:00Z");
readiness.Start(warmupStarted);
Check(readiness.Observe(warmupStarted + TimeSpan.FromMilliseconds(550), true,
          TimeSpan.FromMilliseconds(510), 1920, 1080, hasDecodedFrame: false)
      == HomeVideoReadinessStatus.Waiting,
    "home video remains hidden until the frame server has copied a real frame");
readiness.Start(warmupStarted);
Check(readiness.Observe(warmupStarted + TimeSpan.FromMilliseconds(50), true,
          TimeSpan.FromMilliseconds(50), 1920, 1080) == HomeVideoReadinessStatus.Waiting,
    "home video does not become visible before playback advances past the first frames");
Check(readiness.Observe(warmupStarted + TimeSpan.FromMilliseconds(350), true,
          TimeSpan.FromMilliseconds(310), 1920, 1080) == HomeVideoReadinessStatus.Waiting
      && readiness.Observe(warmupStarted + TimeSpan.FromMilliseconds(400), true,
          TimeSpan.FromMilliseconds(360), 1920, 1080) == HomeVideoReadinessStatus.Waiting
      && readiness.Observe(warmupStarted + TimeSpan.FromMilliseconds(450), true,
          TimeSpan.FromMilliseconds(410), 1920, 1080) == HomeVideoReadinessStatus.Waiting
      && readiness.Observe(warmupStarted + TimeSpan.FromMilliseconds(500), true,
          TimeSpan.FromMilliseconds(460), 1920, 1080) == HomeVideoReadinessStatus.Waiting
      && readiness.Observe(warmupStarted + TimeSpan.FromMilliseconds(550), true,
          TimeSpan.FromMilliseconds(510), 1920, 1080) == HomeVideoReadinessStatus.Ready,
    "home video becomes visible only after dimensions and playback progress stay stable");
readiness.Start(warmupStarted);
readiness.Observe(warmupStarted + TimeSpan.FromMilliseconds(350), true,
    TimeSpan.FromMilliseconds(310), 1920, 1080);
readiness.Observe(warmupStarted + TimeSpan.FromMilliseconds(400), true,
    TimeSpan.FromMilliseconds(360), 1280, 720);
Check(readiness.Observe(warmupStarted + TimeSpan.FromMilliseconds(450), true,
          TimeSpan.FromMilliseconds(410), 1280, 720) == HomeVideoReadinessStatus.Waiting,
    "a late natural-size change restarts the video stability window");
readiness.Start(warmupStarted);
Check(readiness.Observe(warmupStarted + HomeVideoReadinessGate.MaximumWarmup,
          false, TimeSpan.Zero, 0, 0) == HomeVideoReadinessStatus.TimedOut,
    "home video warmup times out instead of exposing an unstable surface indefinitely");

Check(envelope.Content.Banners.Single().TargetUrl == "https://example.invalid/activity/1"
      && envelope.Content.News.Single().TargetUrl == "https://example.invalid/news/1",
    "banner and news links deserialize");
Check(envelope.Content.GetType().GetProperty("ScreenshotPath") == null,
    "HomeContent remains limited to the unified homepage model");

var screenshotEnvelope = HomeContentJson.DeserializeScreenshotPathEnvelope(
    File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "game-screenshot-path-v1.json")));
Check(screenshotEnvelope.GameId == "4162040"
      && screenshotEnvelope.ScreenshotPath?.Contains("4162040", StringComparison.Ordinal) == true,
    "separate Python-owned screenshot path deserializes");

var requestJson = HomeContentJson.SerializeRequest(new HomeContentRequest
{
    RequestId = "request-1",
    GameId = "4162040",
    ProviderId = "auto",
    ExecutablePath = @"D:\Games\ZenlessZoneZero Game\ZenlessZoneZero.exe",
    InstallDirectory = @"D:\Games\ZenlessZoneZero Game",
    CacheFolderName = "ZenlessZoneZero Game",
});
using var requestDocument = JsonDocument.Parse(requestJson);
Check(requestDocument.RootElement.GetProperty("schemaVersion").GetInt32() == 1
      && requestDocument.RootElement.GetProperty("gameId").GetString() == "4162040"
      && requestDocument.RootElement.GetProperty("providerId").GetString() == "auto"
      && requestDocument.RootElement.GetProperty("executablePath").GetString()?.EndsWith("ZenlessZoneZero.exe") == true
      && requestDocument.RootElement.GetProperty("installDirectory").GetString()?.EndsWith("ZenlessZoneZero Game") == true
      && requestDocument.RootElement.GetProperty("cacheFolderName").GetString() == "ZenlessZoneZero Game",
    "C# request uses the camelCase Python contract");

try
{
    HomeContentJson.DeserializeEnvelope("{\"schemaVersion\":2,\"providerId\":\"test\",\"content\":{}}");
    throw new Exception("FAILED: unsupported schema version rejected");
}
catch (JsonException)
{
    checks++;
    Console.WriteLine("PASS: unsupported schema version rejected");
}

Console.WriteLine($"All {checks} checks passed.");
