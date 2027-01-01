using System.Security.Claims;
using FastTranslation.Server.Auth;
using FastTranslation.Server.Domain;
using FastTranslation.Server.Storage;
using Microsoft.AspNetCore.Mvc;

namespace FastTranslation.Server.Api;

/// <summary>账号资料、用量、设备与会话管理。</summary>
public static class AccountEndpoints
{
    /// <summary>注册以当前登录会话为准的账号接口。</summary>
    public static void MapAccountEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/account").WithTags("account").RequireAuthorization();

        group.MapGet("/me", Me);
        group.MapPost("/heartbeat", (ClaimsPrincipal principal, SessionPresence presence) =>
        {
            // 只信认证中间件已核验的会话，不接收客户端指定的用户、设备或时间。
            presence.Record(principal.GetSessionId());
            return Results.NoContent();
        });
        group.MapGet("/usage", Usage);
        group.MapPost("/extension-events", ExtensionStats.TrackAsync)
            .RequireRateLimiting(RateLimiting.ExtensionPolicy)
            .WithMetadata(new RequestSizeLimitAttribute(ExtensionStats.MaxEventBytes));
        group.MapGet("/devices", ListDevices);
        group.MapPost("/devices", RegisterDevice);
        group.MapDelete("/devices/{id:guid}", RemoveDevice);
        group.MapPatch("/profile", UpdateProfile);
        group.MapPost("/password", ChangePassword).RequireRateLimiting(RateLimiting.AuthPolicy);
        // 注销是不可逆的破坏性操作，单独挂认证限流，避免拿着有效令牌反复试密码。
        group.MapPost("/delete", DeleteAccount).RequireRateLimiting(RateLimiting.AuthPolicy);
    }

    private static IResult Me(ClaimsPrincipal principal, AccountStore store, ServerDatabase database)
    {
        return store.FindUserById(principal.GetUserId()) is { } user
            ? Results.Ok(AuthEndpoints.ToAccountDto(user, database))
            : MissingAccount();
    }

    /// <summary>月用量按账号汇总，日用量按选中的设备计算。扩展查询默认使用登录会话绑定的设备。</summary>
    private static IResult Usage(
        ClaimsPrincipal principal,
        [FromQuery] Guid? deviceId,
        [FromQuery] string? fingerprint,
        AccountStore store,
        ServerDatabase database,
        GatewayOptions gateway)
    {
        if (store.FindUserById(principal.GetUserId()) is not { } user) return MissingAccount();

        // 显式选中的设备必须属于当前账号，不能用指纹回退掩盖无效设备。
        if (deviceId is { } id && store.FindDevice(user.Id, id) is null)
        {
            return MissingDevice();
        }

        // 网关按设备扣每日额度，所以只知道自身指纹的客户端（每个客户端都是如此，
        // 登录时注册的就是它）必须能查到自己的当日用量。
        if (deviceId is null && !string.IsNullOrWhiteSpace(fingerprint)
            && store.FindDeviceByFingerprint(user.Id, fingerprint.Trim()) is { } resolved)
        {
            deviceId = resolved.Id;
        }
        // 扩展可直接读取扣量设备的日用量，避免把安装标识放进查询串。旧端仍按原来的显式选择处理。
        if (deviceId is null && fingerprint is null && principal.GetClientKind() == ExtensionStatsStore.ClientKind)
        {
            deviceId = principal.GetDeviceId();
        }

        var tier = Entitlement.EffectiveTier(user.Plan, user.PlanExpiresAt, database.NowUnix);
        var rate = gateway.Speech.QuotaCharsPerSecond;
        return Results.Ok(AuthEndpoints.ToUsageDto(store.ReadUsage(user.Id, deviceId), tier) with
        {
            StandardSpeechCharsPerSecond = rate,
            LiveSpeechCharsPerSecond = SpeechTerms.LiveRate(tier, rate),
        });
    }

    /// <summary>
    /// 唯一可编辑的资料字段。这里检查长度与控制字符，因为这个值会渲染在
    /// 窗口标题区和侧边栏，一个换行或 200 字符长的名字不只是难看，
    /// 而是会直接撑坏布局。
    /// </summary>
    private static IResult UpdateProfile(
        [FromBody] UpdateProfileRequest request,
        ClaimsPrincipal principal,
        AccountStore store,
        ServerDatabase database)
    {
        if (store.FindUserById(principal.GetUserId()) is not { } user) return MissingAccount();

        var name = (request.DisplayName ?? string.Empty).Trim();
        if (name.Length > 24)
        {
            return Results.BadRequest(new ErrorResponse("display_name_too_long"));
        }

        if (name.Any(char.IsControl))
        {
            return Results.BadRequest(new ErrorResponse("display_name_invalid"));
        }

        store.SetDisplayName(user.Id, name);
        var updated = store.FindUserById(user.Id)!;
        return Results.Ok(AuthEndpoints.ToAccountDto(updated, database));
    }

    // v200：访问令牌绑定登录会话。改密结束所有旧会话，本机也须改用回包中的新令牌。
    private static IResult ChangePassword(
        [FromBody] ChangePasswordRequest request,
        ClaimsPrincipal principal,
        AccountStore store,
        TokenService tokens,
        ServerOptions options,
        ServerDatabase database)
    {
        if (store.FindUserById(principal.GetUserId()) is not { } user) return MissingAccount();
        if (CheckCurrentPassword(user, request.CurrentPassword) is { } mismatch) return mismatch;

        var next = request.NewPassword ?? string.Empty;
        // v210: 与注册/重置共用同一套规则（含最大长度）；原实现只查长度下限，
        // 也没有限流，拿到有效令牌就能无限次猜当前密码。
        if (CredentialRules.ValidatePassword(next) is { } passwordError)
        {
            return Results.BadRequest(new ErrorResponse(passwordError));
        }

        if (PasswordHasher.Verify(next, user.PasswordHash))
        {
            return Results.BadRequest(new ErrorResponse("password_unchanged"));
        }

        // v127: 先注册设备再改密码。反过来写时设备数已满的账号会收到 400，
        // 但密码已经改掉、所有 refresh token 也已吊销——用户拿旧密码重试只会得到
        // password_mismatch，等于被锁在外面。
        var device = store.RegisterDevice(
            user.Id,
            string.IsNullOrWhiteSpace(request.DeviceFingerprint) ? "password-change" : request.DeviceFingerprint.Trim(),
            request.DeviceName ?? string.Empty);
        if (device.Device is not { } registered)
        {
            return Results.BadRequest(new ErrorResponse(device.Error!));
        }

        var passwordHash = PasswordHasher.Hash(next);
        if (!store.SetPasswordHash(user.Id, user.PasswordHash, passwordHash))
        {
            return Results.BadRequest(new ErrorResponse("password_mismatch"));
        }

        return AuthEndpoints.IssueTokens(store, tokens, options, database, user with { PasswordHash = passwordHash },
            registered, principal.GetClientKind(), SessionEntry.PasswordChange);
    }

    /// <summary>
    /// 注销账号。要求当前密码 + 键入完整邮箱，两道确认都是为了防止「锁屏没关」
    /// 或误点把学习记录删掉。删除是硬删除，不可恢复。
    /// </summary>
    private static IResult DeleteAccount(
        [FromBody] DeleteAccountRequest request,
        ClaimsPrincipal principal,
        AccountStore store)
    {
        if (store.FindUserById(principal.GetUserId()) is not { } user) return MissingAccount();
        if (CheckCurrentPassword(user, request.Password) is { } mismatch) return mismatch;

        if (!string.Equals((request.Confirmation ?? string.Empty).Trim(), user.Email, StringComparison.OrdinalIgnoreCase))
        {
            return Results.BadRequest(new ErrorResponse("confirmation_mismatch"));
        }

        return store.DeleteUser(user.Id, user.Email)
            ? Results.Ok(new MessageResponse("account_deleted"))
            : MissingAccount();
    }

    private static IResult MissingAccount() => Results.NotFound(new ErrorResponse("account_missing"));

    private static IResult? CheckCurrentPassword(UserRecord user, string? password) =>
        PasswordHasher.Verify(password ?? string.Empty, user.PasswordHash)
            ? null
            : Results.Json(new ErrorResponse("password_mismatch"), statusCode: StatusCodes.Status400BadRequest);

    private static IResult RegisterDevice(
        [FromBody] DeviceRequest request,
        ClaimsPrincipal principal,
        AccountStore store)
    {
        if (string.IsNullOrWhiteSpace(request.Fingerprint))
        {
            return Results.BadRequest(new ErrorResponse("fingerprint_required"));
        }

        var device = store.RegisterDevice(principal.GetUserId(), request.Fingerprint, request.Name ?? string.Empty);
        return device.Device is { } registered
            ? Results.Ok(ToDeviceDto(registered, isCurrent: true))
            : Results.BadRequest(new ErrorResponse(device.Error!));
    }

    /// <summary>设备列表与删除接口使用同一个已认证的设备标识。</summary>
    private static IResult ListDevices(ClaimsPrincipal principal, AccountStore store)
    {
        var currentDeviceId = principal.GetDeviceId();
        var devices = store.ListDevices(principal.GetUserId())
            .Select(device => ToDeviceDto(device, device.Id == currentDeviceId))
            .ToList();

        return Results.Ok(new DeviceListResponse(devices, Plans.MaxDevicesPerAccount));
    }

    /// <summary>
    /// 移除一台设备。当前设备不能从自己身上移除：界面已经隐藏了那个按钮，
    /// 这里再挡一次，免得直接调接口把正在用的设备删掉后一脸茫然。
    /// </summary>
    private static IResult RemoveDevice(
        Guid id,
        ClaimsPrincipal principal,
        AccountStore store)
    {
        var userId = principal.GetUserId();
        if (store.FindDevice(userId, id) is not { } device)
        {
            return MissingDevice();
        }

        if (id == principal.GetDeviceId())
        {
            return Results.BadRequest(new ErrorResponse("device_is_current"));
        }

        return store.DeleteDevice(userId, id)
            ? Results.Ok(ToDeviceDto(device, isCurrent: false))
            : MissingDevice();
    }

    private static IResult MissingDevice() => Results.NotFound(new ErrorResponse("device_missing"));

    private static DeviceDto ToDeviceDto(DeviceRecord device, bool isCurrent) =>
        new(device.Id, device.Name, device.CreatedAt, device.LastSeenAt, isCurrent);
}
