using System.Text.Json;

namespace FastTranslation.Server.Api;

/// <summary>Linux 整机快照。容量、进程组 RSS 为字节，CPU 为百分比，Rx/Tx 为字节/秒。</summary>
internal sealed record HostSample(long Unix, double? Cpu, int Cores, long MemoryTotal, long MemoryAvailable,
    long SwapTotal, long SwapFree, long DiskTotal, long DiskFree, long? Rx, long? Tx, long? Received,
    long? Sent, long? Translation, long? Proxy, long? Exam);

/// <summary>翻译站最近五分钟 HTTP 事件汇总，无原始路径、地址、令牌或请求正文。</summary>
internal sealed record WebSample(long Unix, bool Alert, int Total, int Rejected, int Limited, int AdminDenied,
    int AuthDenied, int Errors, int Malformed, int MaxRejected);

internal sealed record HostPoint(long Unix, double? Cpu, double? Memory, double? Rx, double? Tx);
internal sealed record HostSeries(HostPoint[]? Hour, HostPoint[]? Day, HostPoint[]? Week);
internal sealed record HealthResponse(long AsOfUnix, HostSample? Current, WebSample? Security, bool MemoryHigh,
    int IntervalSeconds, IReadOnlyList<HostPoint> History);

internal static class ServerHealth
{
    private const int MaxBytes = 128 * 1024;
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);
    private static readonly string[] HostFields =
        ["unix", "cpu", "cores", "memoryTotal", "memoryAvailable", "swapTotal", "swapFree", "diskTotal", "diskFree"];
    private static readonly string[] SecurityFields =
        ["unix", "alert", "total", "rejected", "limited", "adminDenied", "authDenied", "errors", "malformed", "maxRejected"];

    public static async Task<IResult> GetAsync(HttpContext context, ServerOptions options, string? range,
        CancellationToken cancellationToken)
    {
        context.Response.Headers.CacheControl = "private, no-store";
        if (range is not (null or "hour" or "day" or "week"))
        {
            return Results.BadRequest(new ErrorResponse("range_invalid"));
        }

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var response = await ReadAsync(options.HostHealthDirectory, now, range ?? "hour", cancellationToken)
            .ConfigureAwait(false);
        return Results.Ok(response);
    }

    internal static async Task<HealthResponse> ReadAsync(string folder, long now, string range,
        CancellationToken cancellationToken)
    {
        var current = await LoadAsync<HostSample>(folder, "current.json", HostFields, cancellationToken).ConfigureAwait(false);
        var security = await LoadAsync<WebSample>(folder, "security.json", SecurityFields, cancellationToken).ConfigureAwait(false);
        var series = await LoadAsync<HostSeries>(folder, "history.json", [], cancellationToken).ConfigureAwait(false);
        var (points, seconds, limit) = range switch
        {
            "day" => (series?.Day, 600, 144),
            "week" => (series?.Week, 3600, 168),
            _ => (series?.Hour, 60, 60),
        };
        var history = (points ?? []).Where(p => p is not null && p.Unix > now - seconds * limit &&
                p.Unix <= now && p.Unix % seconds == 0 && p.Cpu is null or >= 0 and <= 100 &&
                p.Memory is null or >= 0 and <= 100 && p.Rx is null or >= 0 and <= long.MaxValue &&
                p.Tx is null or >= 0 and <= long.MaxValue)
            .DistinctBy(p => p.Unix).OrderBy(p => p.Unix).ToArray();
        return new HealthResponse(now, IsFresh(current, now) ? current : null,
            IsFresh(security, now) ? security : null, HighMemory(series?.Hour, now), seconds, history);
    }

    private static bool HighMemory(HostPoint[]? minutes, long now)
    {
        if (minutes is not { Length: >= 3 }) return false;
        var latest = minutes[^1]?.Unix ?? 0;
        return latest <= now && latest >= now - 125 && latest % 60 == 0 &&
            Enumerable.Range(0, 3).All(i => minutes[^(i + 1)] is { Memory: >= 85 and <= 100 } p &&
                p.Unix == latest - 60 * i);
    }

    private static bool IsFresh(HostSample? s, long now) =>
        s is not null && s.Unix <= now && s.Unix >= now - 35 && s.Cores > 0 &&
        s.MemoryTotal > 0 && s.MemoryAvailable >= 0 && s.MemoryAvailable <= s.MemoryTotal &&
        s.SwapTotal >= s.SwapFree && s.SwapFree >= 0 && s.DiskTotal > 0 && s.DiskFree >= 0 &&
        s.DiskFree <= s.DiskTotal && s.Cpu is null or >= 0 and <= 100 &&
        s.Rx is null or >= 0 && s.Tx is null or >= 0 && s.Sent is null or >= 0 && s.Received is null or >= 0 &&
        s.Translation is null or >= 0 && s.Proxy is null or >= 0 && s.Exam is null or >= 0;

    private static bool IsFresh(WebSample? s, long now) =>
        s is not null && s.Unix <= now && s.Unix >= now - 180 && s.Total >= 0 && s.Malformed >= 0 &&
        s.Rejected >= s.MaxRejected && s.MaxRejected >= 0 && s.AdminDenied >= 0 && s.AuthDenied >= 0 &&
        s.Limited >= 0 && s.Errors >= 0 &&
        (long)s.Rejected + s.Limited + s.Errors + s.AuthDenied + s.AdminDenied <= s.Total;

    // 只投影固定字段。某个独立采集器失联或摘要损坏时不影响其他面板。
    private static async Task<T?> LoadAsync<T>(string folder, string name, string[] fields,
        CancellationToken cancellationToken) where T : class
    {
        if (!Path.IsPathFullyQualified(folder)) return null;
        try
        {
            var file = new FileInfo(Path.Combine(folder, name));
            if (!file.Exists || file.LinkTarget is not null || file.Length is <= 0 or > MaxBytes) return null;
            await using var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read,
                FileShare.Read | FileShare.Delete, 4096, FileOptions.Asynchronous);
            if (stream.Length is <= 0 or > MaxBytes) return null;
            var bytes = new byte[stream.Length];
            await stream.ReadExactlyAsync(bytes, cancellationToken).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(bytes);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || fields.Any(key => !root.TryGetProperty(key, out _))) return null;
            return root.Deserialize<T>(Options);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }
}
