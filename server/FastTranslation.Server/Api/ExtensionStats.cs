using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Serialization;
using FastTranslation.Server.Storage;

namespace FastTranslation.Server.Api;

internal sealed record ExtensionEvent(Guid EventId, string Feature, string Provider, string Result,
    int DurationMs, string Version);

/// <summary>扩展主动上报的功能结果仅用于统计，账号和日期由服务端提供。</summary>
internal static class ExtensionStats
{
    internal const int MaxEventBytes = 512;
    private static readonly JsonSerializerOptions EventJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        AllowDuplicateProperties = false,
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    internal static async Task<IResult> TrackAsync(HttpRequest request, ClaimsPrincipal principal,
        ServerDatabase database, CancellationToken ct)
    {
        if (principal.GetClientKind() != ExtensionStatsStore.ClientKind)
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        if (!request.HasJsonContentType()) return Results.StatusCode(StatusCodes.Status415UnsupportedMediaType);
        if (request.ContentLength > MaxEventBytes) return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);

        // 分块上传也只读到上限的下一个字节，校验前不接受任意扩展字段或客户端自报的账号。
        var buffer = new byte[MaxEventBytes + 1];
        var length = await request.Body.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, ct);
        if (length > MaxEventBytes) return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
        ExtensionEvent? data;
        try
        {
            data = JsonSerializer.Deserialize<ExtensionEvent>(buffer.AsSpan(0, length), EventJson);
        }
        catch (JsonException)
        {
            return InvalidEvent();
        }
        if (data is null || data.EventId == Guid.Empty || data.DurationMs is < 0 or > 600_000
            || !ValidProvider(data.Feature, data.Provider)
            || data.Result is not ("success" or "failure") || !DistributionStats.ValidVersion(data.Version))
            return InvalidEvent();

        ExtensionStatsStore.RecordEvent(database, principal.GetUserId(), principal.GetSessionId(), data);
        return Results.NoContent();
    }

    // 本机 OCR 任务和随后分批发送的翻译分开计数，防止把不同单位的耗时混在一起。
    private static bool ValidProvider(string feature, string provider) => feature switch
    {
        "ocr" or "visual" => provider == "local",
        "pair" => provider == "pair",
        "page" or "selection" or "input" or "video" or "pdf" or "ocr-translation" => provider is "microsoft" or "google" or "ft",
        _ => false,
    };

    private static IResult InvalidEvent() => Results.BadRequest(new ErrorResponse("extension_event_invalid"));

    internal static IResult Report(int? days, ServerDatabase database, SessionPresence presence, HttpResponse response)
    {
        response.Headers.CacheControl = "no-store";
        if (days is not (null or 7 or 30 or 90)) return Results.BadRequest(new ErrorResponse("days_invalid"));
        return Results.Ok(ExtensionStatsStore.Read(database, presence, days ?? 7));
    }
}
