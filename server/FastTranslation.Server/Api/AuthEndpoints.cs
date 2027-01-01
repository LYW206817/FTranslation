using System.Security.Claims;
using FastTranslation.Server.Auth;
using FastTranslation.Server.Domain;
using FastTranslation.Server.Storage;
using Microsoft.AspNetCore.Mvc;

namespace FastTranslation.Server.Api;

/// <summary>
/// 账号端点。每种失败都返回稳定的机器可读 token，让 WPF 客户端可以
/// 自行本地化文案，而不必解析服务端返回的自然语言。
/// </summary>
public static class AuthEndpoints
{
    /// <summary>为太旧、无法上报指纹的客户端准备的兜底指纹。用常量以保证设备行被复用。</summary>
    private const string AnonymousFingerprint = "unidentified";

    public static void MapAuthEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/auth").WithTags("auth").RequireRateLimiting(RateLimiting.AuthPolicy);

        group.MapPost("/code", RequestCode).AllowAnonymous();
        group.MapPost("/password/reset/code", RequestPasswordResetCode).AllowAnonymous();
        group.MapPost("/password/reset", ResetPassword).AllowAnonymous();
        group.MapPost("/register", Register).AllowAnonymous();
        group.MapPost("/login", Login).AllowAnonymous();
        group.MapPost("/refresh", Refresh).AllowAnonymous();
        group.MapPost("/logout", Logout).RequireAuthorization();
    }

    private static async Task<IResult> RequestCode(
        [FromBody] VerificationCodeRequest request,
        VerificationCodeService codes,
        IVerificationMailSender mail,
        ServerOptions options,
        IHostEnvironment environment,
        CancellationToken ct)
    {
        if (CredentialRules.ValidateEmail(request.Email) is { } emailError)
        {
            return Results.BadRequest(new ErrorResponse(emailError));
        }

        if (!options.RequireEmailVerification)
        {
            return Results.Ok(new MessageResponse("verification_disabled"));
        }

        // 与重置密码发码同一道闸：非开发环境没有 SMTP 时验证码只会写进日志，
        // 不能让用户对着永远收不到的验证码等十分钟。
        if (!options.Smtp.IsConfigured && !environment.IsDevelopment())
        {
            return Results.Json(new ErrorResponse("mail_unavailable"),
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        var email = AccountStore.NormalizeEmail(request.Email);
        var issued = codes.Issue(email, VerificationCodeService.RegisterPurpose);
        if (!issued.Sent)
        {
            return Results.Json(
                new ErrorResponse(issued.Error!, $"retry_after_{issued.RetryAfterSeconds}"),
                statusCode: StatusCodes.Status429TooManyRequests);
        }

        await mail.SendCodeAsync(email, issued.Code!, ct);
        return Results.Ok(new MessageResponse("code_sent"));
    }

    /// <summary>
    /// 重置密码的发码入口。无论邮箱是否注册都返回同一个 <c>code_sent</c>，
    /// 不让这个匿名接口变成「这个邮箱在不在我们库里」的探针。
    /// </summary>
    private static async Task<IResult> RequestPasswordResetCode(
        [FromBody] PasswordResetCodeRequest request,
        VerificationCodeService codes,
        IVerificationMailSender mail,
        AccountStore store,
        ServerOptions options,
        IHostEnvironment environment,
        CancellationToken ct)
    {
        if (CredentialRules.ValidateEmail(request.Email) is { } emailError)
        {
            return Results.BadRequest(new ErrorResponse(emailError));
        }

        // 非开发环境没有 SMTP 时，验证码只会写进日志。告诉调用方「发不了」，
        // 别让用户对着一个永远收不到的验证码等十分钟。
        if (!options.Smtp.IsConfigured && !environment.IsDevelopment())
        {
            return Results.Json(new ErrorResponse("mail_unavailable"),
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        var email = AccountStore.NormalizeEmail(request.Email);
        if (store.FindUserByEmail(email) is { Disabled: false })
        {
            var issued = codes.Issue(email, VerificationCodeService.ResetPurpose);
            if (!issued.Sent)
            {
                return Results.Json(
                    new ErrorResponse(issued.Error!, $"retry_after_{issued.RetryAfterSeconds}"),
                    statusCode: StatusCodes.Status429TooManyRequests);
            }

            await mail.SendCodeAsync(email, issued.Code!, ct);
        }

        return Results.Ok(new MessageResponse("code_sent"));
    }

    private static IResult ResetPassword(
        [FromBody] PasswordResetRequest request,
        AccountStore store,
        VerificationCodeService codes)
    {
        if (CredentialRules.ValidateEmail(request.Email) is { } emailError)
        {
            return Results.BadRequest(new ErrorResponse(emailError));
        }

        if (CredentialRules.ValidatePassword(request.NewPassword) is { } passwordError)
        {
            return Results.BadRequest(new ErrorResponse(passwordError));
        }

        var email = AccountStore.NormalizeEmail(request.Email);
        var user = store.FindUserByEmail(email);

        // 与发码接口一致：不通过不同的错误码暴露账号是否存在。
        if (user is null || user.Disabled)
        {
            return Results.BadRequest(new ErrorResponse("reset_invalid"));
        }

        if (codes.Consume(email, request.Code, VerificationCodeService.ResetPurpose) is { } codeError)
        {
            return Results.BadRequest(new ErrorResponse(codeError));
        }

        if (!store.SetPasswordHash(user.Id, user.PasswordHash, PasswordHasher.Hash(request.NewPassword ?? string.Empty)))
        {
            return Results.BadRequest(new ErrorResponse("reset_invalid"));
        }
        return Results.Ok(new MessageResponse("password_reset"));
    }

    private static IResult Register(
        [FromBody] RegisterRequest request,
        AccountStore store,
        VerificationCodeService codes,
        TokenService tokens,
        ServerOptions options,
        ServerDatabase database)
    {
        if (request.ClientKind is not (null or ExtensionStatsStore.ClientKind))
            return Results.BadRequest(new ErrorResponse("client_kind_invalid"));

        if (CredentialRules.ValidateEmail(request.Email) is { } emailError)
        {
            return Results.BadRequest(new ErrorResponse(emailError));
        }

        if (CredentialRules.ValidatePassword(request.Password) is { } passwordError)
        {
            return Results.BadRequest(new ErrorResponse(passwordError));
        }

        var email = AccountStore.NormalizeEmail(request.Email);

        // v143：先查邮箱是否已注册，再消费验证码。反过来会让一次「邮箱已占用」的
        // 失败注册白白烧掉刚发来的验证码，用户得再等一分钟才能重试。
        if (store.FindUserByEmail(email) is not null)
        {
            return Results.Conflict(new ErrorResponse("email_taken"));
        }

        if (options.RequireEmailVerification
            && codes.Consume(email, request.Code, VerificationCodeService.RegisterPurpose) is { } codeError)
        {
            return Results.BadRequest(new ErrorResponse(codeError));
        }

        var user = store.CreateUser(email, PasswordHasher.Hash(request.Password), PlanTier.Free);
        var device = store.RegisterDevice(user.Id, DeviceFingerprint(request.DeviceFingerprint), request.DeviceName ?? string.Empty);
        if (device.Device is not { } registered)
        {
            return Results.BadRequest(new ErrorResponse(device.Error!));
        }

        return IssueTokens(store, tokens, options, database, user, registered, request.ClientKind, SessionEntry.Register);
    }

    private static IResult Login(
        [FromBody] LoginRequest request,
        AccountStore store,
        TokenService tokens,
        ServerOptions options,
        ServerDatabase database)
    {
        if (request.ClientKind is not (null or ExtensionStatsStore.ClientKind))
            return Results.BadRequest(new ErrorResponse("client_kind_invalid"));

        var user = store.FindUserByEmail(AccountStore.NormalizeEmail(request.Email ?? string.Empty));

        // 统一失败：绝不泄露该邮箱是否已注册。
        if (user is null || !PasswordHasher.Verify(request.Password ?? string.Empty, user.PasswordHash))
        {
            return Results.Json(new ErrorResponse("credentials_invalid"), statusCode: StatusCodes.Status401Unauthorized);
        }

        if (user.Disabled)
        {
            return Results.Json(new ErrorResponse("account_disabled"), statusCode: StatusCodes.Status403Forbidden);
        }

        var device = store.RegisterDevice(user.Id, DeviceFingerprint(request.DeviceFingerprint), request.DeviceName ?? string.Empty);
        if (device.Device is not { } registered)
        {
            return Results.BadRequest(new ErrorResponse(device.Error!));
        }

        return IssueTokens(store, tokens, options, database, user, registered, request.ClientKind, SessionEntry.Login);
    }

    private static IResult Refresh(
        [FromBody] RefreshRequest request,
        AccountStore store,
        TokenService tokens,
        ServerOptions options,
        ServerDatabase database,
        RefreshTokenReplayCache replay)
    {
        if (string.IsNullOrWhiteSpace(request.RefreshToken))
        {
            return Results.BadRequest(new ErrorResponse("refresh_token_required"));
        }

        var oldHash = TokenService.HashRefreshToken(request.RefreshToken);
        var result = replay.Run(oldHash, store, () =>
        {
            var refreshToken = TokenService.CreateRefreshToken();
            var expires = database.NowUnix + (options.RefreshTokenDays * 86_400L);
            if (store.RotateRefreshToken(oldHash, TokenService.HashRefreshToken(refreshToken), expires)
                is not { SessionId: { } sessionId } owner)
            {
                return null;
            }

            var user = store.FindUserById(owner.UserId);
            if (user is null || user.Disabled) return null;

            var accessToken = tokens.CreateAccessToken(user.Id, user.Email, Plans.ToWire(user.Plan), out var expiresAt, sessionId);

            // v210: 刷新令牌里有设备 id 就按设备读日用量。原实现硬传 null，免费档
            // 每次刷新后日用量都会被刷成 0/2000，客户端与服务端展示不一致。
            var auth = new AuthResponse(
                accessToken,
                refreshToken,
                SecondsUntil(expiresAt, database),
                ToAccountDto(user, database),
                ToUsageDto(store.ReadUsage(user.Id, owner.DeviceId), Entitlement.EffectiveTier(user.Plan, user.PlanExpiresAt, database.NowUnix)));
            return (auth, user.Id, sessionId);
        });

        return result is { } value
            ? Results.Ok(value)
            : Results.Json(new ErrorResponse("refresh_token_invalid"), statusCode: StatusCodes.Status401Unauthorized);
    }

    private static IResult Logout(ClaimsPrincipal principal, AccountStore store)
    {
        // 只结束当前登录链，避免一台设备退出把同账号其他设备一起踢下线。
        store.RevokeSessionRefreshTokens(principal.GetUserId(), principal.GetSessionId());
        return Results.Ok(new MessageResponse("logged_out"));
    }

    internal static IResult IssueTokens(
        AccountStore store,
        TokenService tokens,
        ServerOptions options,
        ServerDatabase database,
        UserRecord user,
        DeviceRecord device,
        string? clientKind = null,
        SessionEntry entry = SessionEntry.Login)
    {
        var sessionId = Guid.NewGuid();
        var refreshToken = TokenService.CreateRefreshToken();
        if (!store.CreateSession(user, device.Id, sessionId, TokenService.HashRefreshToken(refreshToken),
            database.NowUnix + (options.RefreshTokenDays * 86_400L), clientKind, entry))
        {
            return Results.Json(new ErrorResponse("credentials_invalid"), statusCode: StatusCodes.Status401Unauthorized);
        }
        var accessToken = tokens.CreateAccessToken(user.Id, user.Email, Plans.ToWire(user.Plan), out var expiresAt, sessionId);

        return Results.Ok(new AuthResponse(
            accessToken,
            refreshToken,
            SecondsUntil(expiresAt, database),
            ToAccountDto(user, database),
            ToUsageDto(store.ReadUsage(user.Id, device.Id), Entitlement.EffectiveTier(user.Plan, user.PlanExpiresAt, database.NowUnix))));
    }

    private static int SecondsUntil(DateTimeOffset expiresAt, ServerDatabase database)
        => (int)Math.Max(0, expiresAt.ToUnixTimeSeconds() - database.NowUnix);

    /// <summary>
    /// 过期订阅按免费上报：客户端不能在服务端已按免费限制的同时还显示付费标签，
    /// 否则用户会看到“Pro”旁边挂着 10,000 字符上限。
    /// </summary>
    internal static AccountDto ToAccountDto(UserRecord user, ServerDatabase database)
    {
        var tier = Entitlement.EffectiveTier(user.Plan, user.PlanExpiresAt, database.NowUnix);
        return new AccountDto(
            user.Id,
            user.Email,
            Plans.ToWire(tier),
            Plans.MonthlyQuota(tier),
            Plans.DailyQuota(tier),
            tier == PlanTier.Free ? null : user.PlanExpiresAt,
            user.DisplayName);
    }

    internal static UsageDto ToUsageDto(UsageSnapshot usage, PlanTier plan)
    {
        var quotaMonthly = Plans.MonthlyQuota(plan);
        var quotaDaily = Plans.DailyQuota(plan);
        return new UsageDto(
            usage.MonthlyChars,
            quotaDaily is null ? null : usage.DailyChars,
            quotaMonthly,
            quotaDaily,
            Math.Max(0, quotaMonthly - usage.MonthlyChars),
            quotaDaily is null ? null : Math.Max(0, quotaDaily.Value - usage.DailyChars),
            usage.PeriodStart,
            usage.Day);
    }

    /// <summary>无法提供指纹的客户端同样会拿到一条稳定的设备行。</summary>
    private static string DeviceFingerprint(string? fingerprint)
        => string.IsNullOrWhiteSpace(fingerprint) ? AnonymousFingerprint : fingerprint.Trim();
}
