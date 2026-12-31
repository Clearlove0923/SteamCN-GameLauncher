using System.Net;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using SteamCNGameLauncher.Models;

namespace SteamCNGameLauncher.Services.Update;

public sealed record UpdatePackageDownloadProgress(long BytesReceived, long? TotalBytes, string Stage = "下载完整更新包");

/// <summary>
/// CNB 只使用顺序 GET。优先在临时目录重建 Kachina 完整包，失败时重新下载完整包。
/// 下载完成后必须通过同一 Release 的 SHA256SUMS.txt 校验，才允许执行。
/// </summary>
internal static class KachinaFullPackageDownloader
{
    private static readonly HttpClient Client = new(new SocketsHttpHandler
    {
        AutomaticDecompression = DecompressionMethods.All,
        AllowAutoRedirect = true
    })
    {
        Timeout = Timeout.InfiniteTimeSpan
    };

    public static Task<string> DownloadAsync(
        LauncherUpdateInfo update,
        IProgress<UpdatePackageDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default, Action<string>? log = null) =>
        FetchAsync(Client, update, InstallationPaths.Root, AppInfo.Version, progress, cancellationToken,
            log ?? (_ => { }));

    internal static async Task<string> FetchAsync(HttpClient client, LauncherUpdateInfo update,
        string root, string from, IProgress<UpdatePackageDownloadProgress>? progress,
        CancellationToken cancellationToken, Action<string> log, CnbRequestGate? gate = null)
    {
        gate ??= CnbRequestGate.Shared;
        var name = UpdateSourcePolicy.GetPackageFileName(update.Version);
        var url = UpdateSourcePolicy.GetPackageUrl(UpdateSourceIds.Cnb, update.Version);
        var checksumUrl = UpdateSourcePolicy.GetChecksumUrl(UpdateSourceIds.Cnb, update.Version);
        var directory = Path.Combine(Path.GetTempPath(), "SteamCN-GameLauncher-Updates", Guid.NewGuid().ToString("N"));
        var package = Path.Combine(directory, name);
        var partial = package + ".part";
        var patch = package + ".zip";
        Directory.CreateDirectory(directory);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(45));
            var sums = await GetStringWithRetryAsync(gate, client, checksumUrl, timeout.Token).ConfigureAwait(false);
            var expected = FindHash(sums, name) ?? throw new InvalidDataException($"缺少 {name} 校验值。");
            var to = update.Version.TrimStart('v');
            var patchName = OfflineDelta.Name(from, to);
            var patchHash = FindHash(sums, patchName);
            var fallback = false;
            if (patchHash != null && !update.IsPrerelease && Version.TryParse(to, out var target)
                && target > Version.Parse(from) && Directory.Exists(Path.Combine(root, "app")))
            {
                try
                {
                    log($"从 CNB 顺序下载差分包 {patchName}");
                    var patchUrl = new Uri(new Uri(url), patchName).AbsoluteUri;
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    deadline.CancelAfter(TimeSpan.FromMinutes(10));
                    await DownloadFileWithRetryAsync(gate, client, patchUrl, patch, "下载差分包", progress,
                        deadline.Token, OfflineDelta.MaxPackage).ConfigureAwait(false);
                    await VerifyAsync(patch, patchHash, cancellationToken).ConfigureAwait(false);
                    progress?.Report(new(0, null, "正在本地合成完整更新包"));
                    await Task.Run(() => OfflineDelta.Rebuild(patch, partial, root, from, to, cancellationToken,
                        (done, total) => progress?.Report(new(done, total, "本地合成完整更新包"))),
                        cancellationToken).ConfigureAwait(false);
                    await VerifyAsync(partial, expected, cancellationToken).ConfigureAwait(false);
                    cancellationToken.ThrowIfCancellationRequested();
                    File.Move(partial, package);
                    return package;
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested && ex is not OutOfMemoryException
                    && ex is not HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests })
                {
                    log($"差分更新失败，改为下载完整包：{ex.Message}");
                    fallback = true;
                    TryDelete(partial);
                }
                finally { TryDelete(patch); }
            }

            cancellationToken.ThrowIfCancellationRequested();
            var stage = fallback ? "差分失败，改为下载完整更新包" : "下载完整更新包";
            progress?.Report(new(0, null, stage));
            await DownloadFileWithRetryAsync(gate, client, url, partial, stage, progress, cancellationToken).ConfigureAwait(false);
            await VerifyAsync(partial, expected, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(partial, package);
            return package;
        }
        catch
        {
            TryDelete(partial);
            TryDelete(package);
            TryDeleteDirectory(directory);
            throw;
        }
    }

    private static async Task VerifyAsync(string path, string expected, CancellationToken token)
    {
        await using var file = File.OpenRead(path);
        var digest = Convert.ToHexString(await SHA256.HashDataAsync(file, token).ConfigureAwait(false));
        if (!digest.Equals(expected, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("更新文件 SHA-256 校验失败。");
    }

    private static async Task<string> GetStringWithRetryAsync(CnbRequestGate gate, HttpClient client, string url, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            using var response = await gate.GetAsync(client, url, cancellationToken)
                .ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                await response.Content.LoadIntoBufferAsync(128 * 1024).WaitAsync(cancellationToken).ConfigureAwait(false);
                return await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            }
            if (attempt >= 3 || !IsRetryable(response.StatusCode))
                throw new HttpRequestException(
                    $"下载校验文件失败：HTTP {(int)response.StatusCode} {response.ReasonPhrase}", null,
                    response.StatusCode);
            await Task.Delay(GetRetryDelay(response, attempt), cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task DownloadFileWithRetryAsync(
        CnbRequestGate gate, HttpClient client, string url, string destination, string stage,
        IProgress<UpdatePackageDownloadProgress>? progress,
        CancellationToken cancellationToken, long limit = long.MaxValue)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                TryDelete(destination);
                using var response = await gate.GetAsync(client, url, cancellationToken)
                    .ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    if (attempt >= 3 || !IsRetryable(response.StatusCode))
                        throw new HttpRequestException(
                            $"{stage}失败：HTTP {(int)response.StatusCode} {response.ReasonPhrase}", null,
                            response.StatusCode);
                    await Task.Delay(GetRetryDelay(response, attempt), cancellationToken).ConfigureAwait(false);
                    continue;
                }

                var totalBytes = response.Content.Headers.ContentLength;
                if (totalBytes > limit) throw new InvalidDataException("差分包超过大小限制。");
                await using var source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                await using var output = new FileStream(
                    destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1024 * 1024,
                    FileOptions.Asynchronous | FileOptions.SequentialScan);
                var buffer = new byte[1024 * 1024];
                long received = 0;
                while (true)
                {
                    var read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                    if (read == 0) break;
                    if (received + read > limit) throw new InvalidDataException("差分包超过大小限制。");
                    await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                    received += read;
                    progress?.Report(new UpdatePackageDownloadProgress(received, totalBytes, stage));
                }
                await output.FlushAsync(cancellationToken).ConfigureAwait(false);
                if (totalBytes is > 0 && received != totalBytes.Value)
                    throw new EndOfStreamException(
                        $"更新文件下载不完整：应为 {totalBytes.Value} 字节，实际 {received} 字节。");
                return;
            }
            catch (Exception ex) when (attempt < 3 && !cancellationToken.IsCancellationRequested &&
                                       ex is HttpRequestException { StatusCode: null } or IOException)
            {
                TryDelete(destination);
                await Task.Delay(TimeSpan.FromSeconds(Math.Pow(2, attempt)), cancellationToken)
                    .ConfigureAwait(false);
            }
        }
    }

    private static string? FindHash(string text, string packageName)
    {
        foreach (var line in text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var match = Regex.Match(line, @"^(?<hash>[0-9A-Fa-f]{64})\s+\*?(?<name>.+)$",
                RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
            if (match.Success && string.Equals(match.Groups["name"].Value, packageName,
                    StringComparison.OrdinalIgnoreCase))
                return match.Groups["hash"].Value;
        }
        return null;
    }

    private static bool IsRetryable(HttpStatusCode statusCode) =>
        statusCode == HttpStatusCode.RequestTimeout ||
        (int)statusCode >= 500;

    private static TimeSpan GetRetryDelay(HttpResponseMessage response, int attempt) =>
        response.Headers.RetryAfter?.Delta is { } delay && delay <= TimeSpan.FromMinutes(2)
            ? delay
            : TimeSpan.FromSeconds(Math.Pow(2, attempt));

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch { }
    }

    private static void TryDeleteDirectory(string path)
    {
        try { Directory.Delete(path); } catch { }
    }
}
