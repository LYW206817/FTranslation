using System.Globalization;
using FastTranslation.Server.Domain;
using FastTranslation.Server.Gateway;
using FastTranslation.Server.Storage;
using Microsoft.AspNetCore.Mvc;

namespace FastTranslation.Server.Api;

/// <summary>管理令牌与普通账号会话相互独立，不能用登录态代替管理授权。</summary>
public static class AdminEndpoints
{
    /// <summary>管理接口的共享鉴权请求头，订单和激活码管理沿用同一检查。</summary>
    public const string HeaderName = "X-Admin-Token";

    private const long SecondsPerDay = 86_400;
    private const int DefaultPageSize = 50;
    private const int MaxPageSize = 200;

    /// <summary>注册管理台查询及写入接口，人数更新仍使用独立的限流策略。</summary>
    public static void MapAdminEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/admin").WithTags("admin")
            .RequireRateLimiting(RateLimiting.AdminPolicy);
        group.MapGet("/metrics", Metrics).AddEndpointFilter(RequireAdminToken);
        group.MapGet("/overview", AdminOverview.Get).AddEndpointFilter(RequireAdminToken);
        group.MapGet("/site-stats", SiteStats.Report).AddEndpointFilter(RequireAdminToken);
        group.MapGet("/extension-stats", ExtensionStats.Report).AddEndpointFilter(RequireAdminToken);
        group.MapGet("/growth", DistributionStats.Report).AddEndpointFilter(RequireAdminToken);
        group.MapPost("/distribution/cdn", DistributionStats.Import)
            .WithMetadata(new RequestSizeLimitAttribute(32 * 1024))
            .AddEndpointFilter(RequireAdminToken);
        ConsoleQueries.Map(group);
        group.MapGet("/presence", AdminOverview.Presence)
            .RequireRateLimiting(RateLimiting.AdminPresencePolicy)
            .AddEndpointFilter(RequireAdminToken);
        group.MapGet("/presence/stream", (HttpContext context, AdminPresenceFeed feed, IHostApplicationLifetime host) =>
                feed.ServeAsync(context, host.ApplicationStopping))
            .RequireRateLimiting(RateLimiting.AdminPresenceStreamPolicy)
            .AddEndpointFilter(RequireAdminToken);
        group.MapGet("/usage", Usage).AddEndpointFilter(RequireAdminToken);
        group.MapGet("/gateway/reconciliation", PendingGatewayCharges).AddEndpointFilter(RequireAdminToken);
        group.MapPost("/gateway/reconciliation/{id:guid}/resolve", ResolveGatewayCharge).AddEndpointFilter(RequireAdminToken);
        group.MapGet("/accounts", Accounts).AddEndpointFilter(RequireAdminToken);
        group.MapPost("/accounts/{email}/plan", SetPlan).AddEndpointFilter(RequireAdminToken);
        group.MapPost("/accounts/{email}/disable", Disable).AddEndpointFilter(RequireAdminToken);
        group.MapPost("/accounts/{email}/enable", Enable).AddEndpointFilter(RequireAdminToken);
        group.MapGet("/diagnostics", Diagnostics).AddEndpointFilter(RequireAdminToken);
        group.MapGet("/server-health", ServerHealth.GetAsync)
            .RequireRateLimiting(RateLimiting.HostHealthPolicy)
            .AddEndpointFilter(RequireAdminToken);
        group.MapPost("/codes", CreateCodes).AddEndpointFilter(RequireAdminToken);
    }

    private static IResult Metrics(AccountStore store)
    {
        var (total, free, light, standard, max, active) = store.ReadAccountMetrics();
        return Results.Ok(new AdminMetricsResponse(total, free, light, standard, max, active));
    }

    private static IResult Usage(
        [FromQuery] int? days,
        AccountStore store,
        ServerDatabase database,
        GatewayOptions gateway)
    {
        var window = days ?? 7;
        if (window is < 1 or > 30)
        {
            return Results.BadRequest(new ErrorResponse("days_invalid"));
        }

        // 窗口按 UTC 整日对齐：days=7 返回今天加前 6 个完整日，正好 7 个日桶，
        // 与 /usage/byDay 的 UTC 口径一致；滚动 168 小时会多出第 8 个半天桶。
        var todayStart = QuotaCycle.StartOfUtcDay(database.NowUnix);
        var from = todayStart - ((window - 1) * SecondsPerDay);
        var totals = store.ReadUsageTotals(from);
        var bySource = store.ReadUsageBySource(from)
            .Select(row => new AdminUsageBySource(row.Source, row.Requests, row.Chars, row.CostMicros))
            .ToArray();
        var byDay = ReadUsageDays(store, from, window);
        var buckets = ReadBudgetBuckets(store, gateway);

        return Results.Ok(new AdminUsageResponse(
            window,
            from,
            database.NowUnix,
            new AdminUsageTotals(totals.Requests, totals.Chars, totals.TokensIn, totals.TokensOut, totals.CostMicros),
            bySource,
            byDay,
            buckets));
    }

    private static IReadOnlyList<AdminUsageByDay> ReadUsageDays(AccountStore store, long from, int window)
    {
        var rows = store.ReadUsageByDay(from).ToDictionary(row => row.Day, StringComparer.Ordinal);
        var days = new AdminUsageByDay[window];
        for (var i = 0; i < window; i++)
        {
            var day = DateTimeOffset.FromUnixTimeSeconds(from + (i * SecondsPerDay))
                .ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            // 匿名日账不存无流水的日期。未命中时值元组的三个计数均为零，图表仍须保留该日。
            rows.TryGetValue(day, out var row);
            days[i] = new AdminUsageByDay(day, row.Requests, row.Chars, row.CostMicros);
        }
        return days;
    }

    private static IReadOnlyList<AdminBudgetBucket> ReadBudgetBuckets(AccountStore store, GatewayOptions gateway)
    {
        // 会员普通请求仍展示当天成本，预算为零表示不限；会员语音和旧混合语音保留在来源汇总。
        return GatewayBuckets.All(gateway).Select(bucket =>
        {
            var (settled, pending, _) = store.ReadTodayCosts(bucket.Source);
            return new AdminBudgetBucket(bucket.Source, settled, bucket.BudgetMicros, pending);
        }).ToArray();
    }

    private static IResult PendingGatewayCharges(
        [FromQuery] int? limit, [FromQuery] int? offset, GatewaySettlementStore ledger)
        => Results.Ok(ledger.ReadPending(Math.Clamp(limit ?? DefaultPageSize, 1, MaxPageSize), Math.Max(offset ?? 0, 0)));

    private static IResult ResolveGatewayCharge(Guid id, [FromBody] ResolveGatewayChargeRequest request,
        GatewaySettlementStore ledger, ILoggerFactory loggers)
    {
        if (request.CostMicros is not { } cost || cost is < 0 or > int.MaxValue)
        {
            return Results.BadRequest(new ErrorResponse("cost_invalid"));
        }
        if (!ledger.Resolve(id, cost))
        {
            return Results.Conflict(new ErrorResponse("reconciliation_conflict"));
        }
        loggers.CreateLogger("Admin").LogInformation("admin action=gateway_charge_resolved id={Id}", id);
        return Results.Ok(new MessageResponse("gateway_charge_resolved"));
    }

    private static IResult Accounts(
        [FromQuery] string? query,
        [FromQuery] string? plan,
        [FromQuery] string? effectivePlan,
        [FromQuery] int? limit,
        [FromQuery] int? offset,
        AccountStore store,
        ServerDatabase database)
    {
        // v221: plan 保留原存储档语义；同一秒判断过滤条件和返回的权益，避免跨过到期点时互相矛盾。
        if (!TryPlanFilter(plan, out var stored) || !TryPlanFilter(effectivePlan, out var effective))
        {
            return Results.BadRequest(new ErrorResponse("plan_invalid"));
        }

        var take = limit is > 0 ? Math.Min(limit.Value, MaxPageSize) : DefaultPageSize;
        var skip = offset is > 0 ? offset.Value : 0;
        var now = database.NowUnix;
        var (items, total) = store.ReadAccountPage(query, stored, effective, take, skip, now);
        var accounts = items.Select(item => ToAccountDto(item, now)).ToArray();
        return Results.Ok(new AdminAccountPageResponse(accounts, total, take, skip));
    }

    private static AdminAccountDto ToAccountDto(AdminAccountRow item, long now) => new(
        item.Email,
        Plans.ToWire(item.Plan),
        Plans.ToWire(Entitlement.EffectiveTier(item.Plan, item.PlanExpiresAt, now)),
        item.PlanExpiresAt,
        item.Disabled,
        item.CreatedAt,
        item.LastSeenAt,
        item.MonthlyChars);

    private static bool TryPlanFilter(string? value, out PlanTier? filter)
    {
        filter = null;
        if (string.IsNullOrWhiteSpace(value)) return true;
        if (!Plans.TryParse(value, out var tier)) return false;
        filter = tier;
        return true;
    }

    private static IResult Disable(string email, AccountStore store, ILoggerFactory loggerFactory) =>
        SetDisabled(email, true, store, loggerFactory);

    private static IResult Enable(string email, AccountStore store, ILoggerFactory loggerFactory) =>
        SetDisabled(email, false, store, loggerFactory);

    private static IResult SetDisabled(
        string email,
        bool disabled,
        AccountStore store,
        ILoggerFactory loggerFactory)
    {
        var user = store.FindUserByEmail(email);
        if (user is null)
        {
            return Results.NotFound(new ErrorResponse("account_missing"));
        }

        store.SetDisabled(user.Id, disabled);
        var action = disabled ? "account_disabled" : "account_enabled";

        // 不记录 token / 密码；只记录动作与目标邮箱，供单操作员事后对账。
        loggerFactory.CreateLogger("Admin").LogInformation(
            "admin action={Action} target={Email} result=ok",
            action, user.Email);
        return Results.Ok(new MessageResponse(action));
    }

    private static IResult Diagnostics(GatewayDiagnostics diagnostics, ServerDatabase database, HttpResponse response)
    {
        response.Headers.CacheControl = "no-store";
        var gateway = diagnostics.SnapshotGateway();
        var speech = diagnostics.SnapshotSpeech();
        var (size, wal) = database.ReadFileSizes();
        return Results.Ok(new AdminDiagnosticsResponse(
            diagnostics.StartedAtUnix,
            Math.Max(0, database.NowUnix - diagnostics.StartedAtUnix),
            ToCounters(gateway),
            ToCounters(speech),
            new AdminDatabaseSize(size, wal) { Health = database.ReadHealth() }));
    }

    private static AdminDiagnosticsCounters ToCounters(GatewayDiagnosticsSnapshot snapshot) =>
        new(
            snapshot.Requests,
            snapshot.Failures,
            snapshot.ByReason,
            snapshot.LastFailureAtUnix == 0 ? null : snapshot.LastFailureAtUnix,
            snapshot.LastFailureReason);

    private static IResult SetPlan(
        string email,
        [FromBody] PlanChangeRequest request,
        AccountStore store,
        ServerDatabase database,
        ILoggerFactory loggerFactory)
    {
        if (!Plans.TryParse(request.Plan, out var plan))
        {
            return Results.BadRequest(new ErrorResponse("plan_invalid"));
        }

        var user = store.FindUserByEmail(email);
        if (user is null)
        {
            return Results.NotFound(new ErrorResponse("account_missing"));
        }

        // 升级只换档，不重置有效期。零天才是永久，负数是填错天数，不能据此授予永久权益。
        if (request.Days is < 0)
        {
            return Results.BadRequest(new ErrorResponse("days_invalid"));
        }

        long? expiresAt = request.Days switch
        {
            null => user.PlanExpiresAt,
            0 => null,
            int days => database.NowUnix + (days * SecondsPerDay),
        };

        store.SetPlan(user.Id, plan, expiresAt);
        loggerFactory.CreateLogger("Admin").LogInformation(
            "admin action=plan_changed target={Email} plan={Plan} days={Days}",
            user.Email,
            Plans.ToWire(plan),
            request.Days);
        return Results.Ok(new MessageResponse("plan_updated"));
    }

    /// <summary>激活码本身是凭据，日志只记批次信息，不能记录码值。</summary>
    private static IResult CreateCodes(
        [FromBody] CreateCodesRequest request,
        RedeemStore codes,
        ServerDatabase database,
        ILoggerFactory loggerFactory)
    {
        if (!Plans.TryParse(request.Plan, out var plan) || plan == PlanTier.Free)
        {
            return Results.BadRequest(new ErrorResponse("plan_invalid"));
        }

        var days = request.Days ?? 30;
        if (days is <= 0 or > 3_650)
        {
            return Results.BadRequest(new ErrorResponse("days_invalid"));
        }

        var count = request.Count ?? 1;
        if (count is <= 0 or > 200)
        {
            return Results.BadRequest(new ErrorResponse("count_invalid"));
        }

        var generated = new string[count];
        for (var i = 0; i < count; i++)
        {
            generated[i] = RedeemCode.Generate();
        }

        codes.CreateCodes(generated, plan, days, request.Note ?? string.Empty, database.NowUnix);
        var wirePlan = Plans.ToWire(plan);
        loggerFactory.CreateLogger("Admin").LogInformation(
            "admin action=codes_created plan={Plan} days={Days} count={Count}",
            wirePlan, days, count);
        return Results.Ok(new CreateCodesResponse(generated, wirePlan, days));
    }

    internal static async ValueTask<object?> RequireAdminToken(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var configured = context.HttpContext.RequestServices.GetRequiredService<ServerOptions>().AdminToken;
        var provided = context.HttpContext.Request.Headers[HeaderName].ToString();
        if (string.IsNullOrWhiteSpace(configured) || !CredentialEquals(configured, provided))
        {
            return Results.Json(new ErrorResponse("admin_forbidden"), statusCode: StatusCodes.Status403Forbidden);
        }

        return await next(context).ConfigureAwait(false);
    }

    private static bool CredentialEquals(string expected, string provided)
    {
        var a = System.Text.Encoding.UTF8.GetBytes(expected);
        var b = System.Text.Encoding.UTF8.GetBytes(provided);
        return a.Length == b.Length && System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(a, b);
    }
}
