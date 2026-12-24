using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace SteamCNGameLauncher.Services.Update;

internal sealed record FFmpegStatus(string? Installed, string Latest, DateTimeOffset CheckedAt)
{
    public bool CanInstall => Installed == null || FFmpegUpdateService.IsNewer(Latest, Installed);
}

/// <summary>Only the Windows Essentials stable build. Independent of launcher release channels.</summary>
internal sealed class FFmpegUpdateService
{
    private const string Builds = "https://www.gyan.dev/ffmpeg/builds/";
    private const int Limit = 256 * 1024 * 1024;
    internal static string Executable => Path.Combine(AppContext.BaseDirectory, "tools", "ffmpeg.exe");
    internal static FFmpegUpdateService Instance { get; } = new(Executable,
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SteamCN-GameLauncher", "ffmpeg-check.txt"),
        new HttpClient { Timeout = Timeout.InfiniteTimeSpan, MaxResponseContentBufferSize = 1024 });

    private readonly string _exe;
    private readonly string _cache;
    private readonly HttpClient _http;
    private readonly SemaphoreSlim _gate = new(1);

    internal FFmpegUpdateService(string exe, string cache, HttpClient http) =>
        (_exe, _cache, _http) = (exe, cache, http);

    private static bool Valid(string version) =>
        Regex.IsMatch(version, @"\A[0-9]{1,4}\.[0-9]{1,4}(?:\.[0-9]{1,4})?\z");

    internal static bool IsNewer(string remote, string local)
    {
        static Version Parse(string s) => Version.Parse(s.Count(c => c == '.') == 1 ? s + ".0" : s);
        return Valid(remote) && Valid(local) && Parse(remote) > Parse(local);
    }

    private static async Task<string?> ReadVersionAsync(string path, CancellationToken token)
    {
        if (!File.Exists(path)) return null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        using var process = Process.Start(new ProcessStartInfo(path, "-version")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true
        }) ?? throw new IOException("无法启动 FFmpeg。");
        using var stop = timeout.Token.Register(() =>
        {
            try { process.Kill(); }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        });
        var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
        await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        var banner = await output.ConfigureAwait(false);
        var version = Regex.Match(banner, @"^ffmpeg version ([0-9.]+)(?:-|\s)").Groups[1].Value;
        if (process.ExitCode != 0 || !Valid(version))
            throw new InvalidDataException("无法确认本机 FFmpeg 版本。");
        return version;
    }

    public Task<FFmpegStatus> CheckAsync(bool force, bool install, CancellationToken token,
        IProgress<string>? progress = null) => Task.Run(async () =>
    {
        await _gate.WaitAsync(token);
        try
        {
            var local = await ReadVersionAsync(_exe, token);
            progress?.Report(local == null ? "未安装 FFmpeg" : $"本机版本 {local}");
            if (!force && File.Exists(_cache))
            {
                var time = new DateTimeOffset(File.GetLastWriteTimeUtc(_cache));
                var age = DateTimeOffset.UtcNow - time;
                if (age >= TimeSpan.Zero && age < TimeSpan.FromDays(1) && new FileInfo(_cache).Length <= 64)
                {
                    var cached = (await File.ReadAllTextAsync(_cache, token)).Trim();
                    if (Valid(cached))
                    {
                        var previous = new FFmpegStatus(local, cached, time);
                        // 缓存仅供展示。下载前始终向发布方重新确认版本。
                        if (!install || !previous.CanInstall) return previous;
                    }
                }
            }
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(12));
            var latest = (await _http.GetStringAsync(Builds + "release-version", timeout.Token)).Trim();
            if (!Valid(latest)) throw new InvalidDataException("上游版本格式无效。");
            var result = new FFmpegStatus(local, latest, DateTimeOffset.UtcNow);
            if (install && result.CanInstall)
            {
                progress?.Report($"正在下载并校验 FFmpeg {latest}…");
                await InstallAsync(latest, token);
                result = result with { Installed = latest };
            }
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_cache)!);
                await File.WriteAllTextAsync(_cache, latest, token);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            return result;
        }
        finally { _gate.Release(); }
    }, token);

    private async Task InstallAsync(string version, CancellationToken token)
    {
        var name = $"ffmpeg-{version}-essentials_build";
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var expected = (await _http.GetStringAsync($"{Builds}packages/{name}.zip.sha256", timeout.Token)).Trim();
        if (!Regex.IsMatch(expected, @"\A[0-9a-fA-F]{64}\z"))
            throw new InvalidDataException("未获取到有效的 SHA-256 校验值。");
        timeout.CancelAfter(TimeSpan.FromMinutes(10));
        var ct = timeout.Token;
        Directory.CreateDirectory(Path.GetDirectoryName(_exe)!);
        var temp = _exe + "." + Guid.NewGuid().ToString("N");
        var staged = temp + ".exe";
        try
        {
            using var download = await _http.GetAsync(
                $"https://github.com/GyanD/codexffmpeg/releases/download/{version}/{name}.zip",
                HttpCompletionOption.ResponseHeadersRead, ct);
            download.EnsureSuccessStatusCode();
            await using var archive = new FileStream(temp + ".zip", FileMode.CreateNew, FileAccess.ReadWrite,
                FileShare.None, 81920, FileOptions.Asynchronous | FileOptions.DeleteOnClose);
            await using var input = await download.Content.ReadAsStreamAsync(ct);
            await CopyLimitedAsync(input, archive, ct);
            archive.Position = 0;
            var hash = Convert.ToHexString(await SHA256.HashDataAsync(archive, ct));
            if (!hash.Equals(expected, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("FFmpeg 压缩包校验失败。");
            archive.Position = 0;
            using var zip = new ZipArchive(archive, ZipArchiveMode.Read, leaveOpen: true);
            var entry = zip.GetEntry($"{name}/bin/ffmpeg.exe")
                ?? throw new InvalidDataException("压缩包中缺少 FFmpeg。");
            await using (var content = entry.Open())
            await using (var file = new FileStream(staged, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
                await CopyLimitedAsync(content, file, ct);
            if (await ReadVersionAsync(staged, ct) != version)
                throw new InvalidDataException("FFmpeg 版本校验失败。");
            ct.ThrowIfCancellationRequested();
            // Staging in the same directory keeps the old executable intact until the final rename.
            File.Move(staged, _exe, overwrite: true);
        }
        finally
        {
            try { File.Delete(staged); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private static async Task CopyLimitedAsync(Stream input, Stream output, CancellationToken token)
    {
        var buffer = new byte[81920];
        int count;
        while ((count = await input.ReadAsync(buffer, token)) > 0)
        {
            if (output.Position + count > Limit) throw new InvalidDataException("FFmpeg 文件超过大小限制。");
            await output.WriteAsync(buffer.AsMemory(0, count), token);
        }
    }
}
