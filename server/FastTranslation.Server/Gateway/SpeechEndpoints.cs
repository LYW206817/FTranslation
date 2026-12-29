using System.Security.Claims;
using FastTranslation.Server.Api;
using FastTranslation.Server.Domain;
using FastTranslation.Server.Storage;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Hosting;

namespace FastTranslation.Server.Gateway;

/// <summary>
/// 语音中继端点。所有闸门在 WebSocket 升级之前跑完，失败按普通 HTTP 返回——
/// 客户端在连接阶段就能拿到 429/401，而不是连上之后被掐（见语音与文档翻译设计 §6.1）。
/// </summary>
public static class SpeechEndpoints
{
    private const string StandardPath = "/v1/asr/standard";
    private const string LivePath = "/v1/asr/live";
    private static readonly TimeSpan SessionCheckInterval = TimeSpan.FromSeconds(5);

    /// <summary>注册共享鉴权和语音名额的兼容识别、标准翻译与实时同传入口。</summary>
    public static void MapSpeechEndpoints(this IEndpointRouteBuilder app)
    {
        app.Map("/v1/asr", SpeechAsync)
            .RequireAuthorization()
            .WithTags("gateway");
        app.Map(StandardPath, SpeechAsync)
            .RequireAuthorization()
            .WithTags("gateway");
        app.Map(LivePath, SpeechAsync)
            .RequireAuthorization()
            .WithTags("gateway");
    }

    private static Task SpeechAsync(HttpContext context, ClaimsPrincipal principal,
        AccountStore store, ServerDatabase database, GatewayOptions gateway, GatewayRateLimiter limiter,
        GatewayRequestCapacity capacity, GatewayBudgetGuard budget, GatewayDiagnostics diagnostics,
        IHostApplicationLifetime appLifetime, ILiveTranslationConnector liveConnector,
        IStandardSpeechConnector standardConnector, DashScopeGateway translation)
    {
        diagnostics.RecordSpeechRequest();
        var speech = gateway.Speech;
        if (!speech.Enabled || string.IsNullOrWhiteSpace(gateway.ApiKey))
            return RejectAsync(context, diagnostics, "speech_disabled", StatusCodes.Status503ServiceUnavailable);

        // 独立路径让旧网关明确拒绝同传，不会默默建一条付费 ASR 连接。
        var isLive = context.Request.Path.StartsWithSegments(LivePath);
        var endpoint = isLive ? speech.LiveTranslation.Endpoint(speech.WorkspaceId) : null;
        if (isLive && endpoint is null)
            return RejectAsync(context, diagnostics, "live_translation_disabled", StatusCodes.Status503ServiceUnavailable);

        var userId = principal.GetUserId();
        if (!limiter.TryAcquire(userId, gateway.RequestsPerMinute))
            return RejectAsync(context, diagnostics, "rate_limited");

        var user = store.FindUserById(userId);
        if (user is null || user.Disabled)
            return RejectAsync(context, diagnostics, "account_disabled", StatusCodes.Status403Forbidden);

        var deviceId = principal.GetDeviceId();
        var tier = Entitlement.EffectiveTier(user.Plan, user.PlanExpiresAt, database.NowUnix);
        // v260：旧客户端不能展示会员实时费率，必须在预留额度、连接上游之前拒绝，避免少报多扣。
        if (isLive && tier != PlanTier.Free && !SpeechTerms.CanDisplay(context.Request))
            return RejectAsync(context, diagnostics, "speech_terms_update_required", StatusCodes.Status409Conflict);

        // 只在开场计算一次；续费或到期不重算已预留的会话，也不改写历史用量。
        var rate = isLive ? SpeechTerms.LiveRate(tier, speech.QuotaCharsPerSecond) : speech.QuotaCharsPerSecond;
        var standard = context.Request.Path.StartsWithSegments(StandardPath) ? translation : null;
        var session = new SpeechSession(userId, deviceId, tier, endpoint, store, capacity.Speech, budget, diagnostics,
            standardConnector, standard, rate);
        return session.RunAsync(context, principal, gateway, database, appLifetime, liveConnector);
    }

    private static Task RejectAsync(HttpContext context, GatewayDiagnostics diagnostics, string reason,
        int status = StatusCodes.Status429TooManyRequests, bool quotaExceeded = false)
    {
        diagnostics.RecordSpeechFailure(reason);
        // 同是 429，只有额度耗尽才引导客户端升级或使用自备 Key。
        if (quotaExceeded) context.Response.Headers["X-FT-Quota-Reason"] = reason;
        context.Response.StatusCode = status;
        return context.Response.WriteAsJsonAsync(new ErrorResponse(reason));
    }

    // 一次连接独占一组预留，不能把额度、预算和名额的释放标记放到共享服务上。
    private sealed class SpeechSession(Guid userId, Guid deviceId, PlanTier tier, Uri? endpoint,
        AccountStore store, GatewayPool pool, GatewayBudgetGuard budget, GatewayDiagnostics diagnostics,
        IStandardSpeechConnector standardConnector, DashScopeGateway? translation, int rate)
    {
        // 开场时的有效档位同时决定预算和落账，续签或到期不把同一场成本拆进两个桶。
        private readonly PlanTier _tier = tier;
        private readonly string _source = tier == PlanTier.Free ? GatewayBuckets.FreeSpeech : GatewayBuckets.PaidSpeech;
        private int _seconds;
        private Guid _quotaId;
        private long _estimatedMicros;
        private bool _budgetHeld;
        private bool _entered;
        private bool _released;

        internal async Task RunAsync(HttpContext context, ClaimsPrincipal principal, GatewayOptions gateway,
            ServerDatabase database, IHostApplicationLifetime appLifetime, ILiveTranslationConnector liveConnector)
        {
            var speech = gateway.Speech;
            var dailyBudget = _tier == PlanTier.Free ? speech.DailyBudgetMicros : 0;
            var decision = ReserveQuota(speech, dailyBudget);
            if (!decision.Allowed)
            {
                var reason = decision.Reason ?? "quota_exhausted";
                await RejectAsync(context, diagnostics, reason, quotaExceeded: true).ConfigureAwait(false);
                return;
            }

            if (dailyBudget > 0)
                _estimatedMicros = endpoint is not null ? speech.LiveTranslation.EstimateMicros(_seconds)
                    : Pricing.EstimateSpeechCostMicros(speech.Model, _seconds);
            try
            {
                if (TryEnter(dailyBudget) is { } refusal)
                {
                    await RejectAsync(context, diagnostics, refusal).ConfigureAwait(false);
                    return;
                }
                await RelayAsync(context, principal, gateway, database, appLifetime, liveConnector).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // 只为诊断计数，异常照原样抛出；吞掉会让会话错误从日志里消失。
                diagnostics.RecordSpeechFailure("relay_error");
                throw;
            }
            finally
            {
                Release();
            }
        }

        private QuotaPolicy.Decision ReserveQuota(SpeechOptions speech, long dailyBudget)
        {
            var minimum = checked(speech.MinSeconds * rate);
            var usage = store.ReadUsage(userId, deviceId);
            var decision = QuotaPolicy.Evaluate(_tier, usage.MonthlyChars, usage.DailyChars, minimum);
            if (!decision.Allowed) return decision;

            // v81：预检只看最短会话；整场额度须一次占用，否则并发文本请求会花掉尚未记账的语音额度。
            var remaining = Math.Min(decision.RemainingMonthly, decision.RemainingDaily ?? int.MaxValue);
            // Evaluate 返回的是假设已经扣去最低时长后的余额，实际还没有预留，不能少算一次保底。
            _seconds = SpeechQuota.SessionSeconds(remaining + minimum, rate,
                speech.MinSeconds, speech.MaxSecondsPerSession);
            if (endpoint is not null && dailyBudget > 0)
            {
                // 同传按两种模态预留，不能因为最长会话高于日预算就拒绝所有短会话。
                var available = dailyBudget - store.ReadTodayCostMicros(_source);
                _seconds = (int)Math.Clamp(available / speech.LiveTranslation.EstimateMicros(1), speech.MinSeconds, _seconds);
            }

            var chars = checked(_seconds * rate);
            return store.TryReserveQuota(userId, deviceId, chars, _tier, out _quotaId);
        }

        private string? TryEnter(long dailyBudget)
        {
            if (dailyBudget > 0)
            {
                _budgetHeld = budget.TryReserve(_source, dailyBudget, _estimatedMicros);
                if (!_budgetHeld) return "budget_exhausted";
            }

            // 全站满时不能误导用户去关闭自己并不存在的会话。
            var admission = pool.TryEnter(userId);
            _entered = admission == PoolAdmission.Entered;
            if (_entered) return null;
            return admission == PoolAdmission.Full ? "speech_capacity" : "speech_busy";
        }

        private void Release()
        {
            // v224：finished 承诺可以立即重开，所以正常收尾须先归还名额，外层 finally 不能再退一次。
            if (_released) return;
            _released = true;
            try { store.ReleaseQuota(_quotaId); }
            finally
            {
                if (_entered) pool.Exit(userId);
                if (_budgetHeld) budget.Release(_source, _estimatedMicros);
            }
        }

        private async Task RelayAsync(HttpContext context, ClaimsPrincipal principal, GatewayOptions gateway,
            ServerDatabase database, IHostApplicationLifetime appLifetime, ILiveTranslationConnector liveConnector)
        {
            if (!context.WebSockets.IsWebSocketRequest)
            {
                // 客户端以没有升级头的 HTTP 请求预检，只有闸门全过才返回 400。
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }

            using var socket = await context.WebSockets.AcceptWebSocketAsync().ConfigureAwait(false);
            await using var trace = OpenTrace(context, endpoint is null, translation is not null);
            // v210：Kestrel 停机不主动取消已升级的连接，联动 ApplicationStopping 才能在强制关停前结算。
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(
                context.RequestAborted, appLifetime.ApplicationStopping);
            var authorizer = WatchSessionAsync(store, diagnostics, userId, principal.GetSessionId(), lifetime);
            try
            {
                if (endpoint is not null)
                {
                    var relay = new DashScopeLiveTranslationGateway(gateway.Speech, liveConnector, endpoint, gateway.ApiKey, trace);
                    await relay.RelayAsync(socket, userId, deviceId, store, database, _seconds,
                        _quotaId, _source, rate, Release, lifetime.Token).ConfigureAwait(false);
                }
                else
                {
                    var relay = new DashScopeSpeechGateway(gateway.Speech, gateway.ApiKey,
                        ct => standardConnector.ConnectAsync(gateway.Speech, gateway.ApiKey, ct));
                    var standard = translation is null ? null
                        : new StandardSpeechTranslation(translation, store, database, userId, deviceId, _source,
                            context.RequestServices.GetRequiredService<ILogger<StandardSpeechTranslation>>()) { SpeechTrace = trace };
                    await relay.RelayAsync(socket, userId, deviceId, store, database, _seconds,
                        _quotaId, _source, standard, Release, lifetime.Token).ConfigureAwait(false);
                }
            }
            finally
            {
                lifetime.Cancel();
                await authorizer.ConfigureAwait(false);
            }
        }

        private static LocalSpeechTrace? OpenTrace(HttpContext context, bool standard, bool hasTranslation)
        {
            // 只有本机 QA 的真实升级请求才可消费试验。客户端帧、URL 与请求头不能控制参数。
            if (standard && !hasTranslation || context.Connection.RemoteIpAddress is not { } ip ||
                !System.Net.IPAddress.IsLoopback(ip) ||
                !context.RequestServices.GetRequiredService<IHostEnvironment>().IsEnvironment("LocalQA")) return null;
            return LocalSpeechTrace.Open(context.RequestServices.GetRequiredService<IConfiguration>()[LocalSpeechTrace.EnvironmentKey],
                SpeechSide.Gateway, standard);
        }
    }

    private static async Task WatchSessionAsync(AccountStore store, GatewayDiagnostics diagnostics,
        Guid userId, Guid sessionId, CancellationTokenSource lifetime)
    {
        // 已升级的连接不会再经过 Bearer 中间件，需要在会话结束前主动跟随撤销。
        using var timer = new PeriodicTimer(SessionCheckInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(lifetime.Token).ConfigureAwait(false))
            {
                if (store.FindSessionDevice(userId, sessionId) is null)
                {
                    lifetime.Cancel();
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
            // 客户端退出或会话结束，主动停止轮询。
        }
        catch (SqliteException)
        {
            diagnostics.RecordSpeechFailure("session_check_failed");
            lifetime.Cancel();
        }
    }
}
