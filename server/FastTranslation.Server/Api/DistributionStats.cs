using System.Globalization;
using System.Text.Json.Serialization;
using FastTranslation.Server.Storage;
using Microsoft.AspNetCore.Mvc;

namespace FastTranslation.Server.Api;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record DistributionEvent(Guid Attempt, string Version, string Channel, string Kind, long At, string? Launch);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record TransferPart(Guid Ticket, long Start, long Bytes);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record TransferBatch(string Version, long Size, TransferPart[] Parts);

internal static class DistributionStats
{
    internal static bool ValidVersion(string? value) =>
        value is { Length: >= 5 and <= 17 } && Version.TryParse(value, out var version)
        && version.Build >= 0 && version.Revision == -1 && version.ToString(3) == value
        && version.Major <= 999 && version.Minor <= 9999 && version.Build <= 99999;

    private static bool ValidKind(DistributionEvent e)
    {
        if (e.Kind is "active" or "firstOpen")
        {
            if (e.Launch is not ("manual" or "auto" or "setup" or "update")) return false;
            if (e.Kind == "active") return e.Channel == "client";
        }
        else if (e.Launch is not null) return false;

        if (e.Kind == "verified") return e.Channel == "upgrade";
        return e.Channel is "new" or "upgrade" or "repair" or "reinstall" or "unknown"
            && e.Kind is "setup" or "start" or "installed" or "cancelled" or "failed" or "firstOpen";
    }

    // 桌面事件不带任何凭据。浏览器端的下载完成只能由受保护的 CDN 导入确认。
    internal static IResult Track(HttpRequest request, DistributionEvent data, ServerDatabase database)
    {
        if (request.Headers.ContainsKey("Origin") || request.Headers.ContainsKey("Authorization")
            || request.Headers.ContainsKey("Cookie"))
            return Results.StatusCode(StatusCodes.Status403Forbidden);

        var now = database.NowUnix;
        if (data.Attempt == Guid.Empty || !ValidVersion(data.Version) || !ValidKind(data)
            || data.At < now - DistributionStore.RetryWindow || data.At > now + 300)
            return Results.BadRequest(new ErrorResponse("distribution_event_invalid"));

        DistributionStore.Record(database, data, Math.Min(now, data.At));
        return Results.NoContent();
    }

    internal static IResult Import(TransferBatch batch, ServerDatabase database, HttpResponse response)
    {
        response.Headers.CacheControl = "no-store";
        if (!ValidVersion(batch.Version) || batch.Size is < 1 or > 4_294_967_296
            || batch.Parts is not { Length: >= 1 and <= 200 }
            || batch.Parts.Any(p => p is null || p.Ticket == Guid.Empty || p.Start < 0 || p.Bytes <= 0
                || p.Start >= batch.Size || p.Bytes > batch.Size - p.Start))
            return Results.BadRequest(new ErrorResponse("transfer_invalid"));

        return Results.Ok(DistributionStore.Import(database, batch));
    }

    internal static IResult Report([FromQuery] int? days, [FromQuery] string? from, [FromQuery] string? to,
        ServerDatabase database, HttpResponse response)
    {
        response.Headers.CacheControl = "no-store";
        var now = database.NowUnix;
        var today = DistributionStore.Day(now);
        if (days is < 1 or > 90)
            return Results.BadRequest(new ErrorResponse("range_invalid"));
        var start = today.AddDays(1 - (days ?? 30));
        var end = today;
        if ((from is not null || to is not null) &&
            (days is not null || !TryDay(from, out start) || !TryDay(to, out end) ||
             start.Year < 1970 || end > today || end < start || end.DayNumber - start.DayNumber >= 90))
            return Results.BadRequest(new ErrorResponse("range_invalid"));

        return Results.Ok(GrowthReport.Read(database, now, start, end));
    }

    private static bool TryDay(string? raw, out DateOnly day) =>
        DateOnly.TryParseExact(raw, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out day);
}
