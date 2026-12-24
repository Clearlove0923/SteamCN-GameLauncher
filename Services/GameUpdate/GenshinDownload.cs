using System.Buffers;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;

namespace SteamCNGameLauncher.Services.GameUpdate;

internal sealed class DownloadControl
{
    private volatile TaskCompletionSource? _pause;
    public bool Paused => _pause != null;
    public void Pause() => _pause ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
    public void Resume() => Interlocked.Exchange(ref _pause, null)?.TrySetResult();
    public Task WaitAsync(CancellationToken token) => _pause?.Task.WaitAsync(token) ?? Task.CompletedTask;
}

internal sealed partial class GenshinPreDownloader
{
    private async Task DownloadAsync(PatchPlan plan, string staging, IProgress<PatchProgress> progress,
        CancellationToken token, DownloadControl? control)
    {
        long bytes = 0, transferred = 0, previous = 0;
        var timer = Stopwatch.StartNew();
        var sync = new object();
        void Report(long delta, bool network)
        {
            lock (sync)
            {
                bytes += delta;
                if (network) transferred += delta;
                if (timer.ElapsedMilliseconds < 250 && bytes != plan.Bytes) return;
                double speed = (transferred - previous) / Math.Max(.001, timer.Elapsed.TotalSeconds);
                progress.Report(new("下载并校验", bytes, plan.Bytes, true, speed));
                previous = transferred;
                timer.Restart();
            }
        }

        var options = new ParallelOptions
        {
            MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 2, 2, 6),
            CancellationToken = token
        };
        await Parallel.ForEachAsync(Enumerable.Range(0, plan.Files.Count), options, async (i, ct) =>
        {
            var file = plan.Files[i];
            var path = EnsureSafe(staging, i + ".part");
            var buffer = ArrayPool<byte>.Shared.Rent(131072);
            try
            {
                await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write,
                    FileShare.None, 1, FileOptions.Asynchronous | FileOptions.SequentialScan);
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
                int retries = 0;
                while (output.Position < file.Size)
                {
                    if (control != null) await control.WaitAsync(ct);
                    try
                    {
                        long offset = output.Position;
                        using var request = new HttpRequestMessage(HttpMethod.Get, file.Url);
                        if (offset > 0) request.Headers.Range = new RangeHeaderValue(offset, null);
                        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
                        response.EnsureSuccessStatusCode();
                        if (response.StatusCode == HttpStatusCode.OK && offset > 0)
                        {
                            output.SetLength(0);
                            hash.GetHashAndReset();
                            Report(-offset, false);
                            offset = 0;
                        }
                        var headers = response.Content.Headers;
                        if (response.StatusCode == HttpStatusCode.PartialContent)
                        {
                            var range = headers.ContentRange;
                            if (range?.Unit != "bytes" || range.From != offset || range.To != file.Size - 1 || range.Length != file.Size)
                                throw new InvalidDataException("服务器返回的续传范围不正确。");
                        }
                        else if (response.StatusCode != HttpStatusCode.OK)
                            throw new InvalidDataException("资源响应状态异常。");
                        if ((headers.ContentLength is long length && length != file.Size - offset)
                            || headers.ContentType?.MediaType is "text/html" or "application/json")
                            throw new InvalidDataException("资源响应类型或大小异常。");
                        await using var input = await response.Content.ReadAsStreamAsync(ct);
                        using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        while (output.Position < file.Size)
                        {
                            if (control?.Paused == true) break;
                            idle.CancelAfter(TimeSpan.FromSeconds(45));
                            int n = await input.ReadAsync(buffer, idle.Token);
                            if (n == 0) throw new EndOfStreamException("下载中断。");
                            if (n > file.Size - output.Position) throw new InvalidDataException("资源超过清单大小。");
                            await output.WriteAsync(buffer.AsMemory(0, n), ct);
                            hash.AppendData(buffer, 0, n);
                            Report(n, true);
                        }
                        if (output.Position == file.Size && headers.ContentLength == null &&
                            await input.ReadAsync(buffer.AsMemory(0, 1), idle.Token) != 0)
                            throw new InvalidDataException("资源超过清单大小。");
                    }
                    catch (Exception ex) when (!ct.IsCancellationRequested && retries < 2 && output.Position < file.Size &&
                        ex is HttpRequestException or EndOfStreamException or OperationCanceledException or HttpIOException)
                    {
                        await Task.Delay(500 << retries++, ct);
                    }
                }
                if (!Convert.ToHexString(hash.GetHashAndReset()).Equals(file.Md5, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("差分文件 MD5 校验失败。");
                await output.DisposeAsync();
                ct.ThrowIfCancellationRequested();
                File.Move(path, EnsureSafe(plan.Root, file.Relative), file.ReplaceInvalid);
            }
            finally { ArrayPool<byte>.Shared.Return(buffer); }
        });
        if (control != null) await control.WaitAsync(token);
    }
}
