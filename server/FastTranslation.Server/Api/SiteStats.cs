using System.Text.Json.Serialization;
using FastTranslation.Server.Storage;

namespace FastTranslation.Server.Api;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record SiteEvent(Guid Visitor, string Source, string Device, string Kind,
    Guid? Transfer = null, string? Version = null);

internal static class SiteStats
{
    internal const int MaxEventBytes = 512;
    private static readonly string[] RobotMarkers = ["bot", "spider", "crawler", "slurp", "preview", "monitor", "lighthouse"];

    internal static IResult Track(HttpRequest request, SiteEvent data, ServerDatabase database)
    {
        // 仅接受本站脚本使用的固定维度；不能让任意引荐地址或查询参数成为数据库里的分组键。
        if (!string.Equals(request.Headers.Origin, $"{request.Scheme}://{request.Host}", StringComparison.OrdinalIgnoreCase))
            return Results.StatusCode(StatusCodes.Status403Forbidden);

        if (data.Visitor == Guid.Empty ||
            ((data.Transfer.HasValue || data.Version is not null) &&
             (data.Kind != "download" || !data.Transfer.HasValue || data.Transfer == Guid.Empty ||
              data.Transfer == data.Visitor || !DistributionStats.ValidVersion(data.Version))) ||
            data.Kind is not ("view" or "download" or "intent" or "speech" or "full" or "copy") ||
            data.Device is not ("windows" or "mac" or "android" or "ios" or "linux" or "other") ||
            data.Source is not ("direct" or "baidu" or "bing" or "google" or "sogou" or "github" or "bilibili" or
                "wechat" or "zhihu" or "douyin" or "xiaohongshu" or "weibo" or "qq" or "other"))
        {
            return Results.BadRequest(new ErrorResponse("site_event_invalid"));
        }

        var agent = request.Headers.UserAgent.ToString();
        if (agent.Length > 0 && !RobotMarkers.Any(marker => agent.Contains(marker, StringComparison.OrdinalIgnoreCase)))
            SiteStatsStore.Record(database, data.Visitor, data.Source, data.Device, data.Kind, data.Transfer, data.Version);

        return Results.NoContent();
    }

    internal static IResult Report(int? days, bool? all, ServerDatabase database, HttpResponse response)
    {
        response.Headers.CacheControl = "no-store";
        if (all is true && days is null)
            return Results.Ok(SiteStatsStore.Read(database, null));

        return days is null or 7 or 30 or 90
            && all is not true
            ? Results.Ok(SiteStatsStore.Read(database, days ?? 7))
            : Results.BadRequest(new ErrorResponse("days_invalid"));
    }
}
