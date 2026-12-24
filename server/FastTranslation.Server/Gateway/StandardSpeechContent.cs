using System.Diagnostics;
using System.Net;
using System.Text;

namespace FastTranslation.Server.Gateway;

/// <summary>仅记录标准字幕翻译的请求阶段，不记录文本、账号、请求标识或上游原始响应。</summary>
internal sealed class StandardSpeechContent(string body) : StringContent(body, Encoding.UTF8, "application/json")
{
    private readonly long _started = Stopwatch.GetTimestamp();
    private long _writing;

    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
    {
        // v263：写正文前可能仍在等连接池、DNS 或 TLS；之后还含传输耗时，不能当作纯模型耗时。
        Interlocked.CompareExchange(ref _writing, Stopwatch.GetTimestamp(), 0);
        return base.SerializeToStreamAsync(stream, context, cancellationToken);
    }

    internal void LogTiming(ILogger logger, int status, string attempt, bool canceled, bool deadlineReached, bool hasTranslation)
    {
        var writing = Volatile.Read(ref _writing);
        var end = Stopwatch.GetTimestamp();
        var setup = Stopwatch.GetElapsedTime(_started, writing == 0 ? end : writing);
        // 请求没有进入正文写入阶段时，后半段没有样本，不能记成零耗时。
        long? transferMs = writing == 0 ? null : (long)Stopwatch.GetElapsedTime(writing, end).TotalMilliseconds;
        var outcome = hasTranslation ? "ok" : canceled ? "canceled" : deadlineReached ? "timeout"
            : status is >= 200 and < 300 ? "empty" : "upstream";
        logger.Log(hasTranslation || canceled ? LogLevel.Information : LogLevel.Warning,
            "Standard MT attempt={Attempt} status={Status} outcome={Outcome} setupMs={SetupMs} writeToResultMs={WriteToResultMs}",
            attempt, status, outcome, (long)setup.TotalMilliseconds, transferMs);
    }
}
