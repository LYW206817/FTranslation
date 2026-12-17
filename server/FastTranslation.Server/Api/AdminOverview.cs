using System.Globalization;
using FastTranslation.Server.Storage;
using Microsoft.AspNetCore.Mvc;

namespace FastTranslation.Server.Api;

internal static class AdminOverview
{
    private const int DefaultDays = 14;
    private const int MaxDays = 90;

    internal static IResult Presence(SessionPresence presence, HttpResponse response)
    {
        response.Headers.CacheControl = "no-store";
        return Results.Ok(presence.Read());
    }

    internal static IResult Get([FromQuery] string? from, [FromQuery] string? to,
        ServerDatabase database, SessionPresence presence, HttpResponse response)
    {
        var now = database.NowUnix;
        var today = DateOnly.FromDateTime(DateTimeOffset.FromUnixTimeSeconds(now)
            .ToOffset(AdminOverviewStore.BeijingOffset).DateTime);
        var start = today.AddDays(1 - DefaultDays);
        var end = today;
        if ((from is not null || to is not null) &&
            (!TryDay(from, out start) || !TryDay(to, out end) || start < DateOnly.FromDateTime(DateTime.UnixEpoch) || end < start ||
             end > today || end.DayNumber - start.DayNumber >= MaxDays))
        {
            return Results.BadRequest(new ErrorResponse("range_invalid"));
        }

        response.Headers.CacheControl = "no-store";
        return Results.Ok(AdminOverviewStore.Read(database, presence, now, today, start, end));
    }

    private static bool TryDay(string? value, out DateOnly day) =>
        DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out day);
}
