using System.Text.Json;
using System.Text.Json.Serialization;

namespace FastTranslation.Core.Account;

public sealed partial class AccountApiClient
{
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

    private sealed record CreateOrderBody(string Plan, string Cycle, int SpeechTermsVersion = Speech.SpeechTermsProtocol.Version);

    private sealed record SubmitOrderBody(string PaymentMethod, string PaymentRef);

    private sealed record EmptyBody;

    private sealed class AuthResponse
    {
        [JsonPropertyName("accessToken")] public string AccessToken { get; init; } = string.Empty;
        [JsonPropertyName("refreshToken")] public string RefreshToken { get; init; } = string.Empty;
        [JsonPropertyName("expiresInSeconds")] public int ExpiresInSeconds { get; init; }
        [JsonPropertyName("account")] public AccountResponse Account { get; init; } = new();
        [JsonPropertyName("usage")] public UsageResponse Usage { get; init; } = new();

        // 注册、登录、续签和修改密码都会发回新的会话，过期时间都以收到应答的时间为准。
        public AccountSignIn ToSignIn() => new(
            new AccountSession(AccessToken, RefreshToken, DateTimeOffset.UtcNow.AddSeconds(ExpiresInSeconds), Account.ToProfile()),
            Usage.ToUsage());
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
        [JsonPropertyName("newSpeechTerms")] public bool NewSpeechTerms { get; init; }
        [JsonPropertyName("standardSpeechCharsPerSecond")] public int? StandardSpeechCharsPerSecond { get; init; }
        [JsonPropertyName("liveSpeechCharsPerSecond")] public int? LiveSpeechCharsPerSecond { get; init; }

        public AccountOrder ToOrder()
        {
            // 旧网关没有双模式报价。只有明确适用新条款的订单才必须在付款前拿到两种有效费率。
            if (NewSpeechTerms && (StandardSpeechCharsPerSecond is not > 0 || LiveSpeechCharsPerSecond is not > 0))
                throw new JsonException("Missing speech rates for revised order terms.");

            return new AccountOrder(Id, Plan, Cycle, Days, AmountCents, Status,
                PaymentMethods.Select(item => item.ToMethod()).ToList(),
                PaymentMethod, PaymentRef, CreatedAt, SubmittedAt, ConfirmedAt, CancelledAt, CancelReason,
                NewSpeechTerms, StandardSpeechCharsPerSecond, LiveSpeechCharsPerSecond);
        }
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

        [JsonPropertyName("standardSpeechCharsPerSecond")] public int? StandardSpeechCharsPerSecond { get; init; }
        [JsonPropertyName("liveSpeechCharsPerSecond")] public int? LiveSpeechCharsPerSecond { get; init; }

        public AccountUsage ToUsage() => new(
            UsedMonthlyChars, UsedDailyChars, QuotaMonthlyChars, QuotaDailyChars,
            RemainingMonthlyChars, RemainingDailyChars, PeriodStart, Day, StandardSpeechCharsPerSecond, LiveSpeechCharsPerSecond);
    }
}
