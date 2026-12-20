using FastTranslation.Server.Api;
using FastTranslation.Server.Storage;
using Microsoft.AspNetCore.Mvc;

namespace FastTranslation.Server.Gateway;

/// <summary>
/// 代理网关。刻意做成 OpenAI 兼容端点的形态
/// （<c>POST /v1/chat/completions</c>），这样现有桌面端 provider 无需改协议：
/// 它把 <c>QwenMtOptions.BaseUrl</c> 指向 <c>{server}/v1</c>，并把 access token 发到原先发
/// API key 的位置（设计 §5 阶段二）。
/// </summary>
public static partial class GatewayEndpoints
{
    /// <summary>旧客户端用于设备列表展示的指纹头。</summary>
    public const string DeviceHeaderName = "X-FT-Device";
    /// <summary>客户端为同一次操作保留的请求标识。</summary>
    public const string RequestIdHeaderName = "X-FT-Request-Id";
    /// <summary>标明请求已处理或仍待核对，供客户端决定是否重试。</summary>
    public const string RequestOutcomeHeaderName = "X-FT-Request-Outcome";
    private static readonly object OperationKey = new();

    private enum GatewayRoute { Chat, Image, Ocr }

    /// <summary>注册共用鉴权、限流和记账流程的三个翻译入口。</summary>
    public static void MapGatewayEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/v1").WithTags("gateway").RequireAuthorization()
            .AddEndpointFilter(LimitBeforeReadingAsync);

        MapTranslation(group, "/chat/completions", GatewayRoute.Chat);
        MapTranslation(group, "/image", GatewayRoute.Image);
        MapTranslation(group, "/ocr", GatewayRoute.Ocr);
    }

    private static void MapTranslation(RouteGroupBuilder group, string path, GatewayRoute route)
    {
        // 注册时只绑定固定入口；服务由请求作用域提供，读包、预留和结算的先后顺序不随模型分叉。
        group.MapPost(path, HandleAsync);

        async Task<IResult> HandleAsync(
            HttpContext context,
            [FromServices] GatewayOptions gateway,
            [FromServices] AccountStore accounts,
            [FromServices] ServerDatabase database,
            [FromServices] GatewayBudgetGuard budget,
            [FromServices] GatewayDiagnostics diagnostics,
            [FromServices] DashScopeGateway upstream,
            CancellationToken ct)
        {
            var (request, error) = await ReadRequestAsync(context, route, gateway, diagnostics, ct).ConfigureAwait(false);
            if (error is not null) return error;

            var refusal = TryReserve(context, accounts, database, gateway, budget, diagnostics, request, out var reservation);
            if (refusal is not null) return refusal;

            return await ForwardAsync(context, request, reservation, accounts, database, budget, diagnostics, upstream, ct)
                .ConfigureAwait(false);
        }
    }

    private static async ValueTask<object?> LimitBeforeReadingAsync(
        EndpointFilterInvocationContext invocation, EndpointFilterDelegate next)
    {
        var context = invocation.HttpContext;
        var services = context.RequestServices;
        var gateway = services.GetRequiredService<GatewayOptions>();
        var diagnostics = services.GetRequiredService<GatewayDiagnostics>();
        diagnostics.RecordGatewayRequest();
        if (!gateway.IsConfigured)
        {
            return Fail(diagnostics, StatusCodes.Status503ServiceUnavailable, "gateway_disabled");
        }

        // v199: 大请求在读取与解码前就需要占用名额，否则账号限频保护不到读包的内存。
        var limiter = services.GetRequiredService<GatewayRateLimiter>();
        var capacity = services.GetRequiredService<GatewayRequestCapacity>();
        var userCapacity = services.GetRequiredService<GatewayUserCapacity>();
        var userId = context.User.GetUserId();
        if (!limiter.TryAcquire(userId, gateway.RequestsPerMinute))
        {
            return Fail(diagnostics, StatusCodes.Status429TooManyRequests, "rate_limited");
        }
        // v210: 单账号并发名额先于全站名额，洪水账号只能占自己那一小份；
        // 全站名额被别处占满时不把该账号的计数带出去，所以两者失败都要回滚。
        if (!userCapacity.TryEnter(userId, gateway.MaxConcurrentPerUser))
        {
            return Fail(diagnostics, StatusCodes.Status429TooManyRequests, "rate_limited");
        }
        if (!capacity.TryEnter())
        {
            userCapacity.Exit(userId);
            return Fail(diagnostics, StatusCodes.Status429TooManyRequests, "rate_limited");
        }

        try
        {
            var refusal = CheckOperation(context, diagnostics, userId);
            return refusal ?? await next(invocation).ConfigureAwait(false);
        }
        finally
        {
            capacity.Exit();
            userCapacity.Exit(userId);
        }
    }

    private static IResult? CheckOperation(HttpContext context, GatewayDiagnostics diagnostics, Guid userId)
    {
        if (!context.Request.Headers.TryGetValue(RequestIdHeaderName, out var identifiers)) return null;
        if (identifiers.Count != 1 || !Guid.TryParseExact(identifiers[0], "D", out var id) || id == Guid.Empty)
        {
            return Fail(diagnostics, StatusCodes.Status400BadRequest, "request_id_invalid");
        }

        var key = GatewaySettlementStore.GetOperationKey(userId, id);
        if (context.RequestServices.GetRequiredService<GatewaySettlementStore>().HasOperation(key))
        {
            return AlreadyProcessed(context, diagnostics);
        }
        context.Items[OperationKey] = key;
        return null;
    }

    private static IResult AlreadyProcessed(HttpContext context, GatewayDiagnostics diagnostics)
    {
        context.Response.Headers[RequestOutcomeHeaderName] = "already_processed";
        return Fail(diagnostics, StatusCodes.Status409Conflict, "request_already_processed");
    }

    private static IResult Fail(GatewayDiagnostics diagnostics, int status, string error)
    {
        diagnostics.RecordGatewayFailure(error);
        return Results.Json(new ErrorResponse(error), statusCode: status);
    }
}
