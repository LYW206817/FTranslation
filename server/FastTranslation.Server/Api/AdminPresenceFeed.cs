using System.Runtime.CompilerServices;
using System.Threading.RateLimiting;
using FastTranslation.Server.Storage;

namespace FastTranslation.Server.Api;

internal sealed class AdminPresenceFeed(SessionPresence presence) : IDisposable
{
    private const int MaxStreams = 16;
    private static readonly TimeSpan SampleInterval = TimeSpan.FromSeconds(2);
    private readonly object _gate = new();
    private readonly ConcurrencyLimiter _streams = new(new ConcurrencyLimiterOptions { PermitLimit = MaxStreams });
    private PresenceSnapshot? _snapshot;
    private long _nextSampleAt;

    internal async Task ServeAsync(HttpContext context, CancellationToken stopping)
    {
        // 入口按 IP 限制重连；另限已鉴权的长连接数，避免耗尽服务端连接资源。
        using var lease = _streams.AttemptAcquire();
        if (!lease.IsAcquired)
        {
            context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
            return;
        }

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, stopping);
        context.Response.Headers.CacheControl = "no-store";
        try
        {
            await TypedResults.ServerSentEvents(WatchAsync(stop.Token)).ExecuteAsync(context).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            // 切页、断开或停服是事件流的正常结束，不记为服务异常。
        }
    }

    public void Dispose() => _streams.Dispose();

    private async IAsyncEnumerable<PresenceSnapshot> WatchAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            yield return ReadShared();
            await Task.Delay(SampleInterval, cancellationToken).ConfigureAwait(false);
        }
    }

    private PresenceSnapshot ReadShared()
    {
        lock (_gate)
        {
            // 浏览器独立接收，但不各自查库；只在有订阅时按单调时钟采样。
            if (_snapshot is not null && Environment.TickCount64 < _nextSampleAt) return _snapshot;
            _snapshot = presence.Read();
            _nextSampleAt = Environment.TickCount64 + (long)SampleInterval.TotalMilliseconds;
            return _snapshot;
        }
    }
}
