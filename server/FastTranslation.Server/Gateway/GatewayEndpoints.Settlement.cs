using FastTranslation.Server.Api;
using FastTranslation.Server.Domain;
using FastTranslation.Server.Storage;

namespace FastTranslation.Server.Gateway;

public static partial class GatewayEndpoints
{
    private readonly record struct Reservation(Guid UserId, Guid DeviceId, Guid QuotaId, string Source);
    private readonly record struct BillableUsage(int TokensIn, int TokensOut, long CostMicros);

    private static IResult? TryReserve(
        HttpContext context, AccountStore store, ServerDatabase database, GatewayOptions gateway,
        GatewayBudgetGuard budget, GatewayDiagnostics diagnostics, PreparedRequest request, out Reservation reservation)
    {
        reservation = default;
        var userId = context.User.GetUserId();
        var estimatedCostMicros = request.EstimatedCostMicros;

        // v191: 免费用户把日预算烧穿后，已付费的会员也跟着 429——两类账号共用一个桶。
        // 现在按「有效档位」分桶（订阅到期的与免费同桶，和额度口径一致）；档位要先于预算闸门
        // 读出，所以用户查询提前了，闸门顺序（限流 → 预算 → 禁用 → 额度）不变。
        var user = store.FindUserById(userId);
        var tier = user is null
            ? PlanTier.Free
            : Entitlement.EffectiveTier(user.Plan, user.PlanExpiresAt, database.NowUnix);
        var (source, budgetMicros) = tier == PlanTier.Free
            ? (GatewayBuckets.Free, gateway.DailyBudgetMicros)
            : (GatewayBuckets.Paid, gateway.PaidDailyBudgetMicros);
        if (!budget.TryReserve(source, budgetMicros, estimatedCostMicros))
        {
            return Fail(diagnostics, StatusCodes.Status429TooManyRequests, "budget_exhausted");
        }

        if (user is null || user.Disabled)
        {
            budget.Release(source, estimatedCostMicros);
            return Fail(diagnostics, StatusCodes.Status403Forbidden, "account_disabled");
        }

        var deviceId = context.User.GetDeviceId();
        Guid quotaId;
        QuotaPolicy.Decision decision;
        try
        {
            decision = store.TryReserveQuota(userId, deviceId, request.QuotaChars, tier, out quotaId);
        }
        catch (Exception)
        {
            // 预留失败也要退回预算占用，否则一次数据库异常会让预算闸门永久少一截。
            budget.Release(source, estimatedCostMicros);
            throw;
        }

        if (!decision.Allowed)
        {
            budget.Release(source, estimatedCostMicros);
            // 故意用 429（而不是 403）：客户端会把它读作“额度用尽”并静默切换到
            // 用户自己的 Key，于是套餐耗尽只是让产品降级，而不是把它弄坏。
            var reason = decision.Reason ?? "quota_exhausted";
            context.Response.Headers["X-FT-Quota-Reason"] = reason;
            return Fail(diagnostics, StatusCodes.Status429TooManyRequests, reason);
        }

        reservation = new Reservation(userId, deviceId, quotaId, source);
        return null;
    }

    private static async Task<IResult> ForwardAsync(
        HttpContext context, PreparedRequest request, Reservation reservation, AccountStore accounts, ServerDatabase database,
        GatewayBudgetGuard budget, GatewayDiagnostics diagnostics, DashScopeGateway upstream, CancellationToken ct)
    {
        var ledger = context.RequestServices.GetRequiredService<GatewaySettlementStore>();
        var sent = false;
        var finished = false;
        string? upstreamRequestId = null;
        try
        {
            ct.ThrowIfCancellationRequested();
            // 客户端取消只在持久化前生效；转入账本后由上游自己的时限控制，避免重复发送。
            sent = budget.TransferReservation(reservation.Source, request.EstimatedCostMicros,
                () => ledger.TryBegin(reservation.QuotaId, context.Items[OperationKey] as string,
                    reservation.Source, request.EstimatedCostMicros));
            if (!sent) return AlreadyProcessed(context, diagnostics);

            var response = await request.SendAsync(upstream).ConfigureAwait(false);
            upstreamRequestId = response.UpstreamRequestId;
            if (response.Succeeded)
            {
                var usage = Measure(request, response.Body);
                finished = accounts.RecordUsage(reservation.UserId, reservation.DeviceId, request.QuotaChars, request.Model,
                    usage.TokensIn, usage.TokensOut, usage.CostMicros, database.NowUnix, reservation.Source,
                    reservationId: reservation.QuotaId,
                    gatewayCompletion: new GatewayUsageCompletion(reservation.QuotaId, upstreamRequestId));
                if (!finished) return PendingOutcome(context, diagnostics, StatusCodes.Status502BadGateway, string.Empty);
            }
            else if (response.OutcomeUnknown)
            {
                return PendingOutcome(context, diagnostics, response.StatusCode, response.Body);
            }
            else
            {
                ledger.Reject(reservation.QuotaId);
                finished = true;
                diagnostics.RecordGatewayFailure($"upstream_{response.StatusCode}");
            }
            return Results.Content(response.Body, "application/json", statusCode: response.StatusCode);
        }
        finally
        {
            // 待核对写入失败也不能阻断释放；仅尚未转交账本的预算仍由本请求持有。
            try { if (sent && !finished) ledger.MarkPending(reservation.QuotaId, upstreamRequestId); }
            finally
            {
                try { accounts.ReleaseQuota(reservation.QuotaId); }
                finally { if (!sent) budget.Release(reservation.Source, request.EstimatedCostMicros); }
            }
        }
    }

    private static BillableUsage Measure(PreparedRequest request, string body)
    {
        if (request.Route == GatewayRoute.Image) return new(0, 0, request.EstimatedCostMicros);

        // OCR 只有正输入量才覆盖估算；文本则沿用兼容端点返回的用量，即使为零。
        var reported = request.Route == GatewayRoute.Chat
            ? DashScopeGateway.TryReadUsage(body, out var tokensIn, out var tokensOut)
            : DashScopeGateway.TryReadVisionUsage(body, out tokensIn, out tokensOut) && tokensIn > 0;
        if (!reported)
        {
            tokensIn = request.FallbackInputTokens;
            tokensOut = 0;
        }

        return new((int)Math.Min(tokensIn, int.MaxValue), (int)Math.Min(tokensOut, int.MaxValue),
            Pricing.TextCostMicros(request.Model, tokensIn, tokensOut));
    }

    private static IResult PendingOutcome(HttpContext context, GatewayDiagnostics diagnostics, int statusCode, string body)
    {
        context.Response.Headers[RequestOutcomeHeaderName] = "pending";
        diagnostics.RecordGatewayFailure("upstream_outcome_unknown");
        return Results.Content(body, "application/json", statusCode: statusCode);
    }
}
