using System.Net;

namespace SteamCNGameLauncher.Services.Update;

/// <summary>同一进程内的 CNB 版本检查与附件下载共享冷却，GitHub 不经过此入口。</summary>
internal sealed class CnbRequestGate(TimeProvider clock)
{
    internal static CnbRequestGate Shared { get; } = new(TimeProvider.System);
    private readonly SemaphoreSlim _sending = new(1, 1);
    private long _retryAt;

    internal string? Notice
    {
        get
        {
            var ticks = Volatile.Read(ref _retryAt) - clock.GetUtcNow().UtcTicks;
            if (ticks <= 0) return null;
            var seconds = (long)Math.Ceiling(TimeSpan.FromTicks(ticks).TotalSeconds);
            return $"CNB 请求受限（HTTP 429）。请在 {seconds} 秒后重试，或在设置中手动切换到 GitHub 更新源。";
        }
    }

    internal async Task<HttpResponseMessage> GetAsync(HttpClient client, string url, CancellationToken token,
        string? accept = null)
    {
        await _sending.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (Notice is { } message)
                throw new HttpRequestException(message, null, HttpStatusCode.TooManyRequests);
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            if (accept != null) request.Headers.Accept.ParseAdd(accept);
            var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token)
                .ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.TooManyRequests) return response;

            using (response)
            {
                var now = clock.GetUtcNow();
                var retry = response.Headers.RetryAfter;
                var delay = retry?.Delta ?? (retry?.Date - (response.Headers.Date ?? now));
                var wait = delay is { } valid && valid > TimeSpan.Zero ? valid : TimeSpan.FromMinutes(1);
                var until = now.UtcTicks + Math.Min(wait.Ticks, DateTimeOffset.MaxValue.UtcTicks - now.UtcTicks);
                Volatile.Write(ref _retryAt, until);
                throw new HttpRequestException(Notice, null, HttpStatusCode.TooManyRequests);
            }
        }
        finally { _sending.Release(); }
    }
}
