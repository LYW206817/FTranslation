using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FastTranslation.Core.Account;

/// <summary>
/// 负责 FastTranslation 账号服务（/api/v1/auth、/api/v1/account）。
/// 直接手写在 HttpClient + System.Text.Json 之上：项目禁止引入 HTTP 框架，
/// 而接口面很小。网络或格式问题从不抛异常——所有失败都以
/// <see cref="AccountErrorCode"/> 返回，好让界面只有一条「出问题了」的路径。
/// </summary>
public sealed class AccountApiClient
{
    /// <summary>本机开发时的账号服务地址；`dotnet run` 默认监听 5199。</summary>
    public const string DevelopmentBaseUrl = "http://127.0.0.1:5199";

    /// <summary>备案域名，发布包使用的生产 API 根地址；协议必须是 https。</summary>
    public const string ProductionBaseUrl = "https://ftranslation.cn";

    /// <summary>
    /// 构建期选择默认地址：Debug（本机开发与测试）连 localhost，Release（发出去的安装包）
    /// 连生产。设置页的 AccountBaseUrl 非空时由 App 优先采用，可覆盖这里。
    /// 备案与 DNS 生效前不要把 Release 包发出去——那时生产地址还解析不到。
    /// </summary>
#if DEBUG
    public const string DefaultBaseUrl = DevelopmentBaseUrl;
#else
    public const string DefaultBaseUrl = ProductionBaseUrl;
#endif

    /// <summary>网关与账号接口共用的设备指纹头。放在头里而不是查询串，避免指纹进访问日志。</summary>
    public const string DeviceHeaderName = "X-FT-Device";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private readonly HttpClient _http;
    private readonly string _baseUrl;
    private readonly Action<string>? _transportLog;

    /// <summary>创建账号客户端，可接收仅含主机、端口和错误类别的本地诊断记录。</summary>
    public AccountApiClient(HttpClient http, string? baseUrl = null, Action<string>? transportLog = null)
    {
        _http = http;
        _baseUrl = NormalizeBaseUrl(baseUrl);
        _transportLog = transportLog;
    }

    public string BaseUrl => _baseUrl;

    public static string NormalizeBaseUrl(string? baseUrl)
    {
        var trimmed = (baseUrl ?? string.Empty).Trim();
        if (trimmed.Length == 0) return DefaultBaseUrl;
        return trimmed.TrimEnd('/');
    }

    public async Task<AccountApiResult<AccountSignIn>> RegisterAsync(
        string email, string password, string? verificationCode, string deviceFingerprint, string? deviceName,
        CancellationToken cancellationToken)
    {
        var body = new RegisterBody(email, password, verificationCode, deviceFingerprint, deviceName);
        return await SendSignInAsync("api/v1/auth/register", body, cancellationToken).ConfigureAwait(false);
    }

    public async Task<AccountApiResult<AccountSignIn>> LoginAsync(
        string email, string password, string deviceFingerprint, string? deviceName,
        CancellationToken cancellationToken)
    {
        var body = new LoginBody(email, password, deviceFingerprint, deviceName);
        return await SendSignInAsync("api/v1/auth/login", body, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>轮换 refresh token；旧的会在服务端作废，所以务必保存新的一对令牌。</summary>
    public async Task<AccountApiResult<AccountSignIn>> RefreshAsync(
        string refreshToken, CancellationToken cancellationToken)
    {
        var body = new RefreshBody(refreshToken);
        return await SendSignInAsync("api/v1/auth/refresh", body, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// 请求服务端发送注册验证码。"verification_disabled" 表示这台服务器根本不做邮箱验证——
    /// 调用方必须跳过验证码输入框，而不是显示一个没用的输入项。
    /// </summary>
    public async Task<AccountApiResult<CodeRequestResult>> RequestVerificationCodeAsync(
        string email, CancellationToken cancellationToken)
    {
        var response = await SendAsync(HttpMethod.Post, "api/v1/auth/code", null, new CodeBody(email), cancellationToken)
            .ConfigureAwait(false);
        return await ReadAsync<MessageResponse, CodeRequestResult>(
            response,
            body => new CodeRequestResult(!string.Equals(body.Message, "verification_disabled", StringComparison.Ordinal)),
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// 重置密码的发码入口。服务端无论邮箱是否存在都回 <c>code_sent</c>，
    /// 所以这里不区分结果，界面也只显示「如果该邮箱已注册，验证码会发到邮箱」。
    /// </summary>
    public async Task<AccountApiResult<AccountAction>> RequestPasswordResetCodeAsync(
        string email, CancellationToken cancellationToken)
    {
        var response = await SendAsync(
            HttpMethod.Post, "api/v1/auth/password/reset/code", null, new CodeBody(email), cancellationToken)
            .ConfigureAwait(false);
        return await ReadAsync<MessageResponse, AccountAction>(
            response, body => new AccountAction(body.Message), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>用邮箱验证码重置密码。成功后服务端会吊销所有 refresh token。</summary>
    public async Task<AccountApiResult<AccountAction>> ResetPasswordAsync(
        string email, string code, string newPassword, CancellationToken cancellationToken)
    {
        var response = await SendAsync(
            HttpMethod.Post, "api/v1/auth/password/reset", null,
            new PasswordResetBody(email, code, newPassword), cancellationToken).ConfigureAwait(false);
        return await ReadAsync<MessageResponse, AccountAction>(
            response, body => new AccountAction(body.Message), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// 注销账号。要求当前密码与完整邮箱两个确认；成功后服务端硬删除账号与学习记录。
    /// </summary>
    public async Task<AccountApiResult<AccountAction>> DeleteAccountAsync(
        string accessToken, string password, string confirmation, CancellationToken cancellationToken)
    {
        var response = await SendAsync(
            HttpMethod.Post, "api/v1/account/delete", accessToken,
            new DeleteAccountBody(password, confirmation), cancellationToken).ConfigureAwait(false);
        return await ReadAsync<MessageResponse, AccountAction>(
            response, body => new AccountAction(body.Message), cancellationToken).ConfigureAwait(false);
    }

    public async Task<AccountApiResult<AccountProfile>> GetProfileAsync(
        string accessToken, CancellationToken cancellationToken)
    {
        var response = await SendAsync(HttpMethod.Get, "api/v1/account/me", accessToken, null, cancellationToken)
            .ConfigureAwait(false);
        return await ReadAsync<AccountResponse, AccountProfile>(
            response, body => body.ToProfile(), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// 保存显示名。空串表示清除，界面会改显示邮箱——那是合法的更新，不是校验失败，
    /// 所以照原样发出。
    /// </summary>
    public async Task<AccountApiResult<AccountProfile>> UpdateProfileAsync(
        string accessToken, string displayName, CancellationToken cancellationToken)
    {
        var response = await SendAsync(
            HttpMethod.Patch, "api/v1/account/profile", accessToken, new ProfileBody(displayName), cancellationToken)
            .ConfigureAwait(false);
        return await ReadAsync<AccountResponse, AccountProfile>(
            response, body => body.ToProfile(), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// 修改密码。服务端会吊销所有 refresh token，因此返回一对新令牌：
    /// 其他设备需要重新登录，当前这台继续可用。
    /// </summary>
    public async Task<AccountApiResult<AccountSignIn>> ChangePasswordAsync(
        string accessToken,
        string currentPassword,
        string newPassword,
        string? deviceFingerprint,
        string? deviceName,
        CancellationToken cancellationToken)
    {
        var response = await SendAsync(
            HttpMethod.Post,
            "api/v1/account/password",
            accessToken,
            new PasswordBody(currentPassword, newPassword, deviceFingerprint, deviceName),
            cancellationToken).ConfigureAwait(false);
        return await ReadAsync<AuthResponse, AccountSignIn>(
            response,
            auth => new AccountSignIn(
                new AccountSession(auth.AccessToken, auth.RefreshToken,
                    DateTimeOffset.UtcNow.AddSeconds(auth.ExpiresInSeconds), auth.Account.ToProfile()),
                auth.Usage.ToUsage()),
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// <paramref name="deviceFingerprint"/> 让「今日」那一行有意义：网关按设备计翻译量，
    /// 不给它的话服务端只能上报账号月度数据。
    /// </summary>
    public async Task<AccountApiResult<AccountUsage>> GetUsageAsync(
        string accessToken, CancellationToken cancellationToken, string? deviceFingerprint = null)
    {
        var path = string.IsNullOrWhiteSpace(deviceFingerprint)
            ? "api/v1/account/usage"
            : "api/v1/account/usage?fingerprint=" + Uri.EscapeDataString(deviceFingerprint.Trim());
        var response = await SendAsync(HttpMethod.Get, path, accessToken, null, cancellationToken)
            .ConfigureAwait(false);
        return await ReadAsync<UsageResponse, AccountUsage>(response, body => body.ToUsage(), cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// 账号页的设备列表。指纹放在请求头里，服务端用它标出「这台电脑」；
    /// 不送也不会失败，只是没有当前设备标记。
    /// </summary>
    public async Task<AccountApiResult<AccountDeviceList>> GetDevicesAsync(
        string accessToken, string? deviceFingerprint, CancellationToken cancellationToken)
    {
        var response = await SendAsync(
            HttpMethod.Get, "api/v1/account/devices", accessToken, null, cancellationToken, deviceFingerprint)
            .ConfigureAwait(false);
        return await ReadAsync<DeviceListResponse, AccountDeviceList>(
            response,
            body => new AccountDeviceList(body.Devices.Select(device => device.ToDevice()).ToList(), body.MaxDevices),
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// 移除另一台设备。当前设备的指纹照样要带上：服务端据此拒绝「移除自己」，
    /// 避免界面之外的调用把正在用的设备删掉。
    /// </summary>
    public async Task<AccountApiResult<AccountDevice>> RemoveDeviceAsync(
        string accessToken, Guid deviceId, string? deviceFingerprint, CancellationToken cancellationToken)
    {
        var response = await SendAsync(
            HttpMethod.Delete,
            "api/v1/account/devices/" + deviceId.ToString("D"),
            accessToken,
            null,
            cancellationToken,
            deviceFingerprint).ConfigureAwait(false);
        return await ReadAsync<DeviceResponse, AccountDevice>(
            response, body => body.ToDevice(), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>仅凭登录令牌发送空心跳；收到 204 才算成功，传输失败或旧服务不支持时返回 false。</summary>
    public async Task<bool> HeartbeatAsync(string accessToken, CancellationToken cancellationToken)
    {
        // 服务端从已认证的会话取身份和接收时间，不需要客户端时钟、设备指纹或使用记录。
        var (response, _) = await SendAsync(HttpMethod.Post, "api/v1/account/heartbeat",
            accessToken, null, cancellationToken).ConfigureAwait(false);
        using (response) return response?.StatusCode == HttpStatusCode.NoContent;
    }

    /// <summary>尽力而为：退出登录失败绝不能阻塞本地令牌清除。</summary>
    public async Task<AccountApiResult<bool>> LogoutAsync(string accessToken, CancellationToken cancellationToken)
    {
        var (response, failure) = await SendAsync(
            HttpMethod.Post, "api/v1/auth/logout", accessToken, new EmptyBody(), cancellationToken).ConfigureAwait(false);
        response?.Dispose();
        return failure is null ? AccountApiResult<bool>.Ok(true) : AccountApiResult<bool>.Fail(AccountErrorCode.Network, failure);
    }

    /// <summary>
    /// 把购买的激活码兑换成订阅天数。响应带回新套餐与刷新后的用量表，
    /// 调用方不必再跑一趟拉资料。
    /// </summary>
    public async Task<AccountApiResult<AccountRedeem>> RedeemAsync(
        string accessToken, string code, CancellationToken cancellationToken)
    {
        var response = await SendAsync(
            HttpMethod.Post, "api/v1/redeem", accessToken, new RedeemBody(code), cancellationToken).ConfigureAwait(false);
        return await ReadAsync<RedeemResponse, AccountRedeem>(
            response,
            reply => new AccountRedeem(reply.Account.ToProfile(), reply.Usage.ToUsage()),
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>创建订阅订单。金额与天数由服务端算，客户端只传套餐和周期。</summary>
    public async Task<AccountApiResult<AccountOrder>> CreateOrderAsync(
        string accessToken, string plan, string cycle, CancellationToken cancellationToken)
    {
        var response = await SendAsync(
            HttpMethod.Post, "api/v1/orders", accessToken, new CreateOrderBody(plan, cycle),
            cancellationToken).ConfigureAwait(false);
        return await ReadOrderAsync(response, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>当前待处理订单；没有时服务端回 order_missing，调用方按「没有」处理。</summary>
    public async Task<AccountApiResult<AccountOrder>> GetCurrentOrderAsync(
        string accessToken, CancellationToken cancellationToken)
    {
        var response = await SendAsync(
            HttpMethod.Get, "api/v1/orders/current", accessToken, null, cancellationToken).ConfigureAwait(false);
        return await ReadOrderAsync(response, cancellationToken).ConfigureAwait(false);
    }

    public async Task<AccountApiResult<AccountOrder>> GetOrderAsync(
        string accessToken, Guid orderId, CancellationToken cancellationToken)
    {
        var response = await SendAsync(
            HttpMethod.Get, "api/v1/orders/" + orderId.ToString("D"), accessToken, null,
            cancellationToken).ConfigureAwait(false);
        return await ReadOrderAsync(response, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>提交完整交易单号。服务端会去空白、去重并转成待审核。</summary>
    public async Task<AccountApiResult<AccountOrder>> SubmitOrderAsync(
        string accessToken, Guid orderId, string paymentMethod, string paymentRef,
        CancellationToken cancellationToken)
    {
        var response = await SendAsync(
            HttpMethod.Post,
            "api/v1/orders/" + orderId.ToString("D") + "/submit",
            accessToken,
            new SubmitOrderBody(paymentMethod, paymentRef),
            cancellationToken).ConfigureAwait(false);
        return await ReadOrderAsync(response, cancellationToken).ConfigureAwait(false);
    }

    public async Task<AccountApiResult<AccountAction>> CancelOrderAsync(
        string accessToken, Guid orderId, CancellationToken cancellationToken)
    {
        var response = await SendAsync(
            HttpMethod.Post, "api/v1/orders/" + orderId.ToString("D") + "/cancel", accessToken,
            new EmptyBody(), cancellationToken).ConfigureAwait(false);
        return await ReadAsync<MessageResponse, AccountAction>(
            response, body => new AccountAction(body.Message), cancellationToken).ConfigureAwait(false);
    }

    private async Task<AccountApiResult<AccountOrder>> ReadOrderAsync(
        (HttpResponseMessage? Response, string? Failure) response, CancellationToken cancellationToken) =>
        await ReadAsync<OrderResponse, AccountOrder>(
            response, body => body.ToOrder(), cancellationToken).ConfigureAwait(false);

    private async Task<AccountApiResult<AccountSignIn>> SendSignInAsync(
        string path, object body, CancellationToken cancellationToken)
    {
        var response = await SendAsync(HttpMethod.Post, path, null, body, cancellationToken).ConfigureAwait(false);
        return await ReadAsync<AuthResponse, AccountSignIn>(
            response,
            auth => new AccountSignIn(
                new AccountSession(auth.AccessToken, auth.RefreshToken,
                    DateTimeOffset.UtcNow.AddSeconds(auth.ExpiresInSeconds), auth.Account.ToProfile()),
                auth.Usage.ToUsage()),
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<(HttpResponseMessage? Response, string? Failure)> SendAsync(
        HttpMethod method, string path, string? accessToken, object? body, CancellationToken cancellationToken,
        string? deviceFingerprint = null)
    {
        using var request = new HttpRequestMessage(method, _baseUrl + "/" + path);
        if (body is not null) request.Content = JsonContent.Create(body, body.GetType(), options: JsonOptions);
        if (!string.IsNullOrWhiteSpace(accessToken))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        }
        if (!string.IsNullOrWhiteSpace(deviceFingerprint))
        {
            request.Headers.TryAddWithoutValidation(DeviceHeaderName, deviceFingerprint.Trim());
        }
        // v208：账号接口只返回短 JSON，读完再结束 HTTP 操作，让客户端超时也覆盖卡住的响应体。
        try
        {
            var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            return (response, null);
        }
        catch (Exception ex) when (IsTransport(ex))
        {
            var failure = DescribeTransportFailure(ex, cancellationToken);
            // v208：异常原文可能带查询参数或代理信息；只记录目标主机和受控的错误类别。
            if (!cancellationToken.IsCancellationRequested && request.RequestUri is { } uri)
                _transportLog?.Invoke($"account transport: {method} host={uri.IdnHost}:{uri.Port} failure={failure}");
            return (null, failure);
        }
    }

    private static async Task<AccountApiResult<TOut>> ReadAsync<TWire, TOut>(
        (HttpResponseMessage? Response, string? Failure) result, Func<TWire, TOut> map, CancellationToken cancellationToken)
        where TWire : class
        where TOut : class
    {
        if (result.Response is not { } response)
            return AccountApiResult<TOut>.Fail(AccountErrorCode.Network, result.Failure);
        using (response)
        {
            string payload;
            try
            {
                payload = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (IsTransport(ex))
            {
                return AccountApiResult<TOut>.Fail(AccountErrorCode.Network, DescribeTransportFailure(ex, cancellationToken));
            }

            if (!response.IsSuccessStatusCode)
            {
                return AccountApiResult<TOut>.Fail(MapFailure(response.StatusCode, payload));
            }

            try
            {
                var wire = JsonSerializer.Deserialize<TWire>(payload, JsonOptions);
                return wire is null
                    ? AccountApiResult<TOut>.Fail(AccountErrorCode.InvalidResponse)
                    : AccountApiResult<TOut>.Ok(map(wire));
            }
            catch (JsonException)
            {
                return AccountApiResult<TOut>.Fail(AccountErrorCode.InvalidResponse);
            }
        }
    }

    private static AccountErrorCode MapFailure(HttpStatusCode status, string payload)
    {
        var code = ReadErrorCode(payload);
        if (code is not null)
        {
            switch (code)
            {
                case "email_taken": return AccountErrorCode.EmailTaken;
                case "email_invalid":
                case "email_required":
                case "email_too_long":
                    return AccountErrorCode.EmailInvalid;
                case "credentials_invalid": return AccountErrorCode.InvalidCredentials;
                case "account_disabled": return AccountErrorCode.AccountDisabled;
                // 服务端已经找不到这个用户（注销/清库）；映射成 Unauthorized 才会让
                // AccountCoordinator 清掉本地死会话并提示重新登录，而不是一直「服务器出错了」。
                case "account_missing": return AccountErrorCode.Unauthorized;
                case "code_invalid":
                case "code_expired":
                case "code_missing":
                case "code_attempts_exceeded":
                    return AccountErrorCode.Verification;
                case "code_recently_sent": return AccountErrorCode.RateLimited;
                case "redeem_code_invalid": return AccountErrorCode.CodeInvalid;
                case "redeem_code_used": return AccountErrorCode.CodeUsed;
                case "redeem_code_revoked": return AccountErrorCode.CodeRevoked;
                case "redeem_plan_downgrade": return AccountErrorCode.PlanDowngrade;
                case "password_mismatch": return AccountErrorCode.PasswordMismatch;
                case "password_too_short": return AccountErrorCode.PasswordTooShort;
                case "password_unchanged": return AccountErrorCode.PasswordUnchanged;
                case "display_name_too_long":
                case "display_name_invalid": return AccountErrorCode.InvalidProfile;
                case "device_limit_reached": return AccountErrorCode.DeviceLimit;
                case "device_is_current": return AccountErrorCode.DeviceIsCurrent;
                case "device_missing": return AccountErrorCode.DeviceMissing;
                case "confirmation_mismatch": return AccountErrorCode.ConfirmationMismatch;
                case "mail_unavailable": return AccountErrorCode.MailUnavailable;
                case "reset_invalid": return AccountErrorCode.ResetInvalid;
                case "order_pending": return AccountErrorCode.OrderPending;
                case "order_missing": return AccountErrorCode.OrderMissing;
                case "order_not_pending": return AccountErrorCode.OrderNotPending;
                case "payment_ref_used": return AccountErrorCode.PaymentRefUsed;
                case "payment_ref_invalid": return AccountErrorCode.PaymentRefInvalid;
                case "payment_method_invalid": return AccountErrorCode.PaymentMethodInvalid;
                case "payment_unavailable": return AccountErrorCode.PaymentUnavailable;
                case "upgrade_requires_support": return AccountErrorCode.UpgradeRequiresSupport;
            }
        }
        return status switch
        {
            HttpStatusCode.Unauthorized => AccountErrorCode.Unauthorized,
            HttpStatusCode.TooManyRequests => AccountErrorCode.RateLimited,
            HttpStatusCode.Forbidden => AccountErrorCode.AccountDisabled,
            >= HttpStatusCode.InternalServerError => AccountErrorCode.Server,
            _ => AccountErrorCode.Server,
        };
    }

    private static string? ReadErrorCode(string payload)
    {
        if (payload.Length == 0) return null;
        try
        {
            using var document = JsonDocument.Parse(payload);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return null;
            return document.RootElement.TryGetProperty("error", out var error)
                && error.ValueKind == JsonValueKind.String
                    ? error.GetString()
                    : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool IsTransport(Exception ex) =>
        ex is HttpRequestException or OperationCanceledException or TimeoutException or IOException;

    private static string DescribeTransportFailure(Exception ex, CancellationToken cancellationToken) => ex switch
    {
        TimeoutException or OperationCanceledException when !cancellationToken.IsCancellationRequested => nameof(TimeoutException),
        HttpRequestException { InnerException: SocketException { SocketErrorCode: SocketError.ConnectionRefused } }
            => nameof(SocketError.ConnectionRefused),
        HttpRequestException request => request.HttpRequestError.ToString(),
        _ => ex.GetType().Name,
    };

    // ---- 线上数据结构（服务端用 camelCase，按不区分大小写匹配） ----

    private sealed record CodeBody(string Email);

    private sealed record PasswordResetBody(string Email, string Code, string NewPassword);

    private sealed record DeleteAccountBody(string Password, string Confirmation);

    private sealed class MessageResponse
    {
        [JsonPropertyName("message")] public string Message { get; init; } = string.Empty;
    }

    private sealed record RegisterBody(
        string Email, string Password, string? Code, string DeviceFingerprint, string? DeviceName);

    private sealed record LoginBody(string Email, string Password, string DeviceFingerprint, string? DeviceName);

    private sealed record RefreshBody(string RefreshToken);

    private sealed record RedeemBody(string Code);

    private sealed record ProfileBody(string DisplayName);

    private sealed record PasswordBody(
        string CurrentPassword, string NewPassword, string? DeviceFingerprint, string? DeviceName);

    private sealed record CreateOrderBody(string Plan, string Cycle);

    private sealed record SubmitOrderBody(string PaymentMethod, string PaymentRef);

    private sealed record EmptyBody;

    private sealed class AuthResponse
    {
        [JsonPropertyName("accessToken")] public string AccessToken { get; init; } = string.Empty;
        [JsonPropertyName("refreshToken")] public string RefreshToken { get; init; } = string.Empty;
        [JsonPropertyName("expiresInSeconds")] public int ExpiresInSeconds { get; init; }
        [JsonPropertyName("account")] public AccountResponse Account { get; init; } = new();
        [JsonPropertyName("usage")] public UsageResponse Usage { get; init; } = new();
    }

    private sealed class RedeemResponse
    {
        [JsonPropertyName("account")] public AccountResponse Account { get; init; } = new();
        [JsonPropertyName("usage")] public UsageResponse Usage { get; init; } = new();
    }

    private sealed class OrderResponse
    {
        [JsonPropertyName("id")] public Guid Id { get; init; }
        [JsonPropertyName("plan")] public string Plan { get; init; } = "free";
        [JsonPropertyName("cycle")] public string Cycle { get; init; } = "monthly";
        [JsonPropertyName("days")] public int Days { get; init; }
        [JsonPropertyName("amountCents")] public int AmountCents { get; init; }
        [JsonPropertyName("status")] public string Status { get; init; } = "pending_payment";
        [JsonPropertyName("paymentMethods")] public List<PaymentMethodResponse> PaymentMethods { get; init; } = [];
        [JsonPropertyName("paymentMethod")] public string PaymentMethod { get; init; } = string.Empty;
        [JsonPropertyName("paymentRef")] public string PaymentRef { get; init; } = string.Empty;
        [JsonPropertyName("createdAt")] public long CreatedAt { get; init; }
        [JsonPropertyName("submittedAt")] public long? SubmittedAt { get; init; }
        [JsonPropertyName("confirmedAt")] public long? ConfirmedAt { get; init; }
        [JsonPropertyName("cancelledAt")] public long? CancelledAt { get; init; }
        [JsonPropertyName("cancelReason")] public string CancelReason { get; init; } = string.Empty;

        public AccountOrder ToOrder() => new(
            Id, Plan, Cycle, Days, AmountCents, Status,
            PaymentMethods.Select(item => item.ToMethod()).ToList(),
            PaymentMethod, PaymentRef, CreatedAt, SubmittedAt, ConfirmedAt, CancelledAt, CancelReason);
    }

    private sealed class PaymentMethodResponse
    {
        [JsonPropertyName("method")] public string Method { get; init; } = string.Empty;
        [JsonPropertyName("label")] public string Label { get; init; } = string.Empty;
        [JsonPropertyName("qrDataUrl")] public string QrDataUrl { get; init; } = string.Empty;

        public AccountPaymentMethod ToMethod() => new(Method, Label, QrDataUrl);
    }

    private sealed class AccountResponse
    {
        [JsonPropertyName("id")] public Guid Id { get; init; }
        [JsonPropertyName("email")] public string Email { get; init; } = string.Empty;
        [JsonPropertyName("plan")] public string Plan { get; init; } = "free";
        [JsonPropertyName("quotaMonthly")] public int QuotaMonthly { get; init; }
        [JsonPropertyName("quotaDaily")] public int? QuotaDaily { get; init; }
        [JsonPropertyName("planExpiresAt")] public long? PlanExpiresAt { get; init; }
        [JsonPropertyName("displayName")] public string DisplayName { get; init; } = string.Empty;

        public AccountProfile ToProfile() =>
            new(Id, Email, Plan, QuotaMonthly, QuotaDaily, PlanExpiresAt, DisplayName);
    }

    private sealed class DeviceListResponse
    {
        [JsonPropertyName("devices")] public List<DeviceResponse> Devices { get; init; } = new();
        [JsonPropertyName("maxDevices")] public int MaxDevices { get; init; }
    }

    private sealed class DeviceResponse
    {
        [JsonPropertyName("id")] public Guid Id { get; init; }
        [JsonPropertyName("name")] public string Name { get; init; } = string.Empty;
        [JsonPropertyName("createdAt")] public long CreatedAt { get; init; }
        [JsonPropertyName("lastSeenAt")] public long LastSeenAt { get; init; }
        [JsonPropertyName("isCurrent")] public bool IsCurrent { get; init; }

        public AccountDevice ToDevice() => new(Id, Name, CreatedAt, LastSeenAt, IsCurrent);
    }

    private sealed class UsageResponse
    {
        [JsonPropertyName("usedMonthlyChars")] public int UsedMonthlyChars { get; init; }
        [JsonPropertyName("usedDailyChars")] public int? UsedDailyChars { get; init; }
        [JsonPropertyName("quotaMonthlyChars")] public int QuotaMonthlyChars { get; init; }
        [JsonPropertyName("quotaDailyChars")] public int? QuotaDailyChars { get; init; }
        [JsonPropertyName("remainingMonthlyChars")] public int RemainingMonthlyChars { get; init; }
        [JsonPropertyName("remainingDailyChars")] public int? RemainingDailyChars { get; init; }
        [JsonPropertyName("periodStart")] public string PeriodStart { get; init; } = string.Empty;
        [JsonPropertyName("day")] public string Day { get; init; } = string.Empty;

        public AccountUsage ToUsage() => new(
            UsedMonthlyChars, UsedDailyChars, QuotaMonthlyChars, QuotaDailyChars,
            RemainingMonthlyChars, RemainingDailyChars, PeriodStart, Day);
    }
}
