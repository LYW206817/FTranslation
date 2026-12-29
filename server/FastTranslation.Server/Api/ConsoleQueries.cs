using System.Text.Json.Serialization;
using FastTranslation.Server.Domain;
using FastTranslation.Server.Storage;

namespace FastTranslation.Server.Api;

/// <summary>搜索条件可能包含邮箱、交易单号或激活码，只从请求体读取，不写入 URL。</summary>
internal static class ConsoleQueries
{
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    internal sealed record Search(string? Status, string? Method, string? Plan, string? Query,
        string? Email, int? Limit, int? Offset);

    internal static void Map(RouteGroupBuilder group)
    {
        group.MapPost("/console/{view}", Read)
            .RequireRateLimiting(RateLimiting.ConsoleReadPolicy)
            .AddEndpointFilter(AdminEndpoints.RequireAdminToken);
    }

    private static IResult Read(string view, Search search, ServerDatabase database, HttpResponse response)
    {
        response.Headers.CacheControl = "no-store";
        if (search.Limit is < 1 or > 200 || search.Offset is < 0 ||
            search.Query?.Length > 320 || search.Email?.Length > 320 ||
            search.Email is not null && string.IsNullOrWhiteSpace(search.Email))
            return Results.BadRequest(new ErrorResponse("filter_invalid"));

        var status = search.Status ?? "all";
        if (!ValidFilters(view, status, search))
            return Results.BadRequest(new ErrorResponse("filter_invalid"));

        PlanTier? tier = null;
        if (search.Plan is not null)
        {
            if (!Plans.TryParse(search.Plan, out var parsed))
                return Results.BadRequest(new ErrorResponse("plan_invalid"));
            tier = parsed;
        }

        var filter = new ConsoleFilter(status, search.Method, tier, search.Query?.Trim(), search.Email?.Trim(),
            search.Limit ?? 20, search.Offset ?? 0);
        return Results.Ok(ConsoleStore.Read(database, view, filter));
    }

    private static bool ValidFilters(string view, string status, Search search) => view switch
    {
        "orders" => (status == "all" || OrderStatus.IsKnown(status)) &&
            search.Method is null or "alipay" or "wechat" && search.Plan is null,
        "accounts" => status is "all" or "member" or "expire" or "off" && search.Method is null,
        "codes" => RedeemStore.IsKnownStatus(status) && search.Method is null,
        _ => false,
    };
}
