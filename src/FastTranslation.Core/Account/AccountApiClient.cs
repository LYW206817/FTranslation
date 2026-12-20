using System.Net;
using System.Net.Sockets;

namespace FastTranslation.Core.Account;

/// <summary>
/// 负责 FastTranslation 账号服务（/api/v1/auth、/api/v1/account）。
/// 直接手写在 HttpClient + System.Text.Json 之上：项目禁止引入 HTTP 框架，
/// 而接口面很小。网络或格式问题从不抛异常——所有失败都以
/// <see cref="AccountErrorCode"/> 返回，好让界面只有一条「出问题了」的路径。
/// </summary>
public sealed partial class AccountApiClient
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

    private static readonly EmptyBody EmptyRequest = new();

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
        return await ReadAsync<AuthResponse, AccountSignIn>(response, auth => auth.ToSignIn(), cancellationToken)
            .ConfigureAwait(false);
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
            HttpMethod.Post, "api/v1/auth/logout", accessToken, EmptyRequest, cancellationToken).ConfigureAwait(false);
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
            EmptyRequest, cancellationToken).ConfigureAwait(false);
        return await ReadAsync<MessageResponse, AccountAction>(
            response, body => new AccountAction(body.Message), cancellationToken).ConfigureAwait(false);
    }

    private static Task<AccountApiResult<AccountOrder>> ReadOrderAsync(
        (HttpResponseMessage? Response, string? Failure) response, CancellationToken cancellationToken) =>
        ReadAsync<OrderResponse, AccountOrder>(response, body => body.ToOrder(), cancellationToken);

    private async Task<AccountApiResult<AccountSignIn>> SendSignInAsync(
        string path, object body, CancellationToken cancellationToken)
    {
        var response = await SendAsync(HttpMethod.Post, path, null, body, cancellationToken).ConfigureAwait(false);
        return await ReadAsync<AuthResponse, AccountSignIn>(response, auth => auth.ToSignIn(), cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<(HttpResponseMessage? Response, string? Failure)> SendAsync(
        HttpMethod method, string path, string? accessToken, object? body, CancellationToken cancellationToken,
        string? deviceFingerprint = null)
    {
        using var request = new HttpRequestMessage(method, _baseUrl + "/" + path);
        AccountApiJson.ConfigureRequest(request, accessToken, body);
        // 订单可能在另一台设备上创建，读回付款码时也要确认当前客户端能解释扣费规则。
        if (path.StartsWith("api/v1/orders/", StringComparison.Ordinal))
            request.Headers.Add(Speech.SpeechTermsProtocol.Header, Speech.SpeechTermsProtocol.HeaderValue);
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

            return AccountApiJson.Decode(response, payload, map, MapError);
        }
    }

    private static AccountErrorCode? MapError(string? code) => code switch
    {
        "email_taken" => AccountErrorCode.EmailTaken,
        "email_invalid" or "email_required" or "email_too_long" => AccountErrorCode.EmailInvalid,
        "credentials_invalid" => AccountErrorCode.InvalidCredentials,
        "account_disabled" => AccountErrorCode.AccountDisabled,
        // 服务端已经找不到这个用户（注销/清库）；映射成 Unauthorized 才会让
        // AccountCoordinator 清掉本地死会话并提示重新登录，而不是一直「服务器出错了」。
        "account_missing" => AccountErrorCode.Unauthorized,
        "code_invalid" or "code_expired" or "code_missing" or "code_attempts_exceeded" =>
            AccountErrorCode.Verification,
        "code_recently_sent" => AccountErrorCode.RateLimited,
        "redeem_code_invalid" => AccountErrorCode.CodeInvalid,
        "redeem_code_used" => AccountErrorCode.CodeUsed,
        "redeem_code_revoked" => AccountErrorCode.CodeRevoked,
        "redeem_plan_downgrade" => AccountErrorCode.PlanDowngrade,
        "password_mismatch" => AccountErrorCode.PasswordMismatch,
        "password_too_short" => AccountErrorCode.PasswordTooShort,
        "password_unchanged" => AccountErrorCode.PasswordUnchanged,
        "display_name_too_long" or "display_name_invalid" => AccountErrorCode.InvalidProfile,
        "device_limit_reached" => AccountErrorCode.DeviceLimit,
        "device_is_current" => AccountErrorCode.DeviceIsCurrent,
        "device_missing" => AccountErrorCode.DeviceMissing,
        "confirmation_mismatch" => AccountErrorCode.ConfirmationMismatch,
        "mail_unavailable" => AccountErrorCode.MailUnavailable,
        "reset_invalid" => AccountErrorCode.ResetInvalid,
        "speech_terms_update_required" => AccountErrorCode.SpeechTermsUpdateRequired,
        "order_pending" => AccountErrorCode.OrderPending,
        "order_missing" => AccountErrorCode.OrderMissing,
        "order_not_pending" => AccountErrorCode.OrderNotPending,
        "payment_ref_used" => AccountErrorCode.PaymentRefUsed,
        "payment_ref_invalid" => AccountErrorCode.PaymentRefInvalid,
        "payment_method_invalid" => AccountErrorCode.PaymentMethodInvalid,
        "payment_unavailable" => AccountErrorCode.PaymentUnavailable,
        "upgrade_requires_support" => AccountErrorCode.UpgradeRequiresSupport,
        _ => null,
    };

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
}
