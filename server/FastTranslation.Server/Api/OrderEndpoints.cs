using System.Security.Claims;
using System.Text;
using FastTranslation.Server.Domain;
using FastTranslation.Server.Orders;
using FastTranslation.Server.Storage;
using Microsoft.AspNetCore.Mvc;

namespace FastTranslation.Server.Api;

/// <summary>
/// 套餐订阅订单。金额、天数与可用收款方式全部由服务端决定；客户端只传套餐、周期与条款展示能力。
/// 付款成功没有回调，订单停在 pending_review，等运营在后台核对交易单号后确认开通。
/// </summary>
public static class OrderEndpoints
{
    public static void MapOrderEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/orders").WithTags("orders")
            .RequireAuthorization()
            .RequireRateLimiting(RateLimiting.AuthPolicy);

        group.MapPost("", Create);
        group.MapGet("/current", Current);
        group.MapGet("/{id:guid}", Get);
        group.MapPost("/{id:guid}/submit", Submit);
        group.MapPost("/{id:guid}/cancel", Cancel);
    }

    private static IResult Create(
        [FromBody] CreateOrderRequest request,
        ClaimsPrincipal principal,
        AccountStore accounts,
        OrderStore orders,
        PaymentQrProvider payments,
        ServerDatabase database, GatewayOptions gateway)
    {
        var user = accounts.FindUserById(principal.GetUserId());
        if (user is null) return Results.NotFound(new ErrorResponse("account_missing"));
        if (user.Disabled) return Results.Forbid();

        if (!Plans.TryParse(request.Plan, out var plan) || plan == PlanTier.Free)
        {
            return Results.BadRequest(new ErrorResponse("plan_invalid"));
        }

        if (!OrderPricing.TryParseCycle(request.Cycle, out var cycle))
        {
            return Results.BadRequest(new ErrorResponse("cycle_invalid"));
        }

        if (!OrderPricing.TryPrice(plan, cycle, out var amountCents))
        {
            return Results.BadRequest(new ErrorResponse("plan_invalid"));
        }

        var now = database.NowUnix;
        var active = Entitlement.EffectiveTier(user.Plan, user.PlanExpiresAt, now);
        if (active != PlanTier.Free)
        {
            // 降档会损失用户已买的时长；升级涉及人工补差价。两者都不走自助下单。
            if (plan < active) return Results.Conflict(new ErrorResponse("plan_downgrade"));
            if (plan > active) return Results.Conflict(new ErrorResponse("upgrade_requires_support"));
        }

        if (orders.FindCurrent(user.Id) is { } existing)
        {
            // 不返回旧订单的付款码：客户端拿到 409 后会再请求 /current 并展示它。
            return Results.Conflict(new ErrorResponse("order_pending"));
        }

        if (payments.Methods.Count == 0)
        {
            return Results.Json(new ErrorResponse("payment_unavailable"),
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        var newSpeechTerms = user.SpeechTermsVersion == SpeechTerms.Revised
            || gateway.Speech.LiveTranslation.NewPurchaseTermsEnabled
                && user.SpeechTermsVersion == SpeechTerms.NeverSubscribed && user.Plan == PlanTier.Free;
        // 付款码之前要能展示条款；老客户端不必升级就能继续按旧条款续费。
        if (newSpeechTerms && request.SpeechTermsVersion != FastTranslation.Core.Speech.SpeechTermsProtocol.Version)
            return Results.Conflict(new ErrorResponse("speech_terms_update_required"));

        var order = orders.Create(user.Id, plan, cycle, OrderPricing.Days(cycle), amountCents, now, newSpeechTerms);
        return order is null
            ? Results.Conflict(new ErrorResponse("order_pending"))
            : Results.Ok(ToDto(order, payments, gateway));
    }

    // v257：另一台旧客户端也能找回未付款的订单，不能让它在看不到新条款时展示付款码或提交。
    private static bool NeedsUpdate(OrderRecord order, HttpRequest http) =>
        order.NewSpeechTerms && order.Status == OrderStatus.PendingPayment && !SpeechTerms.CanDisplay(http);

    private static IResult Present(OrderRecord order, HttpRequest http, PaymentQrProvider payments, GatewayOptions gateway) =>
        NeedsUpdate(order, http) ? Results.Conflict(new ErrorResponse("speech_terms_update_required"))
            : Results.Ok(ToDto(order, payments, gateway));

    private static IResult Current(HttpRequest http, ClaimsPrincipal principal, OrderStore orders, PaymentQrProvider payments, GatewayOptions gateway)
    {
        var order = orders.FindCurrent(principal.GetUserId());
        return order is null
            ? Results.NotFound(new ErrorResponse("order_missing"))
            : Present(order, http, payments, gateway);
    }

    private static IResult Get(Guid id, HttpRequest http, ClaimsPrincipal principal, OrderStore orders, PaymentQrProvider payments, GatewayOptions gateway)
    {
        var order = orders.Find(id);
        if (order is null || order.UserId != principal.GetUserId())
        {
            return Results.NotFound(new ErrorResponse("order_missing"));
        }

        return Present(order, http, payments, gateway);
    }

    private static IResult Submit(
        Guid id,
        HttpRequest http,
        [FromBody] SubmitOrderRequest request,
        ClaimsPrincipal principal,
        OrderStore orders,
        PaymentQrProvider payments,
        ServerDatabase database, GatewayOptions gateway)
    {
        var order = orders.Find(id);
        if (order is null || order.UserId != principal.GetUserId())
        {
            return Results.NotFound(new ErrorResponse("order_missing"));
        }

        if (order.Status != OrderStatus.PendingPayment)
        {
            return Results.Conflict(new ErrorResponse("order_not_pending"));
        }

        if (NeedsUpdate(order, http))
            return Results.Conflict(new ErrorResponse("speech_terms_update_required"));

        var method = (request.PaymentMethod ?? string.Empty).Trim().ToLowerInvariant();
        if (!payments.TryGet(method, out _))
        {
            return Results.BadRequest(new ErrorResponse("payment_method_invalid"));
        }

        var paymentRef = NormalizePaymentRef(request.PaymentRef);
        if (paymentRef.Length is < 6 or > 64)
        {
            return Results.BadRequest(new ErrorResponse("payment_ref_invalid"));
        }

        var result = orders.Submit(id, principal.GetUserId(), method, paymentRef, database.NowUnix);
        return result switch
        {
            OrderStore.SubmitResult.DuplicateRef => Results.Conflict(new ErrorResponse("payment_ref_used")),
            OrderStore.SubmitResult.NotPending => Results.Conflict(new ErrorResponse("order_not_pending")),
            _ => Results.Ok(ToDto(orders.Find(id)!, payments, gateway)),
        };
    }

    private static IResult Cancel(
        Guid id,
        ClaimsPrincipal principal,
        OrderStore orders,
        ServerDatabase database)
    {
        var order = orders.Find(id);
        if (order is null || order.UserId != principal.GetUserId())
        {
            return Results.NotFound(new ErrorResponse("order_missing"));
        }

        if (order.Status != OrderStatus.PendingPayment)
        {
            return Results.Conflict(new ErrorResponse("order_not_pending"));
        }

        return orders.Cancel(id, principal.GetUserId(), allowReview: false, "user_cancelled", database.NowUnix)
            ? Results.Ok(new MessageResponse("order_cancelled"))
            : Results.Conflict(new ErrorResponse("order_not_pending"));
    }

    /// <summary>
    /// 账单详情整段粘贴时可能带「交易单号：」或空格；优先取最长的连续数字串，
    /// 没有足够长的数字串就保留去空白后的原文。交易单号不是密码，不在这里做格式猜测。
    /// </summary>
    internal static string NormalizePaymentRef(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        var compact = string.Concat(value.Where(c => !char.IsWhiteSpace(c)));
        var best = new StringBuilder();
        var current = new StringBuilder();
        foreach (var c in compact)
        {
            if (char.IsAsciiDigit(c))
            {
                current.Append(c);
                continue;
            }

            if (current.Length > best.Length) best = new StringBuilder(current.ToString());
            current.Clear();
        }

        if (current.Length > best.Length) best = new StringBuilder(current.ToString());
        return best.Length >= 12 ? best.ToString() : compact;
    }

    private static OrderDto ToDto(OrderRecord order, PaymentQrProvider payments, GatewayOptions gateway)
    {
        var methods = payments.Methods
            .Select(qr => new PaymentMethodDto(qr.Method, qr.Label, qr.DataUrl))
            .ToArray();
        return new OrderDto(
            order.Id,
            Plans.ToWire(order.Plan),
            order.Cycle,
            order.Days,
            order.AmountCents,
            order.Status,
            methods,
            order.PaymentMethod,
            order.PaymentRef,
            order.CreatedAt,
            order.SubmittedAt,
            order.ConfirmedAt,
            order.CancelledAt,
            order.CancelReason,
            // 首购付款前账号仍是免费档，不能拿当前账号的同传费率给新订单报价。
            order.NewSpeechTerms,
            order.NewSpeechTerms ? gateway.Speech.QuotaCharsPerSecond : null,
            order.NewSpeechTerms ? SpeechTerms.RevisedLiveCharsPerSecond : null);
    }
}
