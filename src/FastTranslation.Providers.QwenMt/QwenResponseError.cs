using System.Text.Json;
using FastTranslation.Core;

namespace FastTranslation.Providers.QwenMt;

internal static class QwenResponseError
{
    private const int MaxDetailLength = 200;

    internal static TranslationError Classify(int statusCode, string body, bool includeDetails)
    {
        // 额度用尽和临时限流可能共用 429；先看错误码，避免重试已经耗尽的额度。
        if (QuotaRefusal.Describe(body) is { } quota)
            return new TranslationError(TranslationErrorCode.QuotaExhausted, quota);

        if (statusCode is 401 or 403) return TranslationError.Authentication();
        if (statusCode == 429) return TranslationError.RateLimited();
        if (statusCode < 400) return new TranslationError(TranslationErrorCode.Unknown, $"HTTP {statusCode}");

        // 文本错误只展示状态码；图片和 OCR 保留上游诊断及原有的「响应异常」前缀。
        var detail = includeDetails ? ExtractErrorDetail(body) : string.Empty;
        var suffix = detail.Length == 0 ? string.Empty : $":{detail}";
        if (statusCode >= 500)
            return new TranslationError(TranslationErrorCode.ServerError, $"服务端错误({statusCode}){suffix}");

        var message = $"请求被拒绝({statusCode}){suffix}";
        return includeDetails
            ? TranslationError.InvalidResponse(message)
            : new TranslationError(TranslationErrorCode.InvalidResponse, message);
    }

    private static string ExtractErrorDetail(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return string.Empty;
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return Clip(body);
            var code = ReadString(doc.RootElement, "code");
            var message = ReadString(doc.RootElement, "message");
            if (code.Length > 0 && message.Length > 0) return Clip($"{code}:{message}");
            return Clip(code.Length > 0 ? code : message);
        }
        catch (JsonException)
        {
            // 反代也可能返回纯文本错误页，只保留简短提示。
            return Clip(body);
        }
    }

    private static string ReadString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;

    private static string Clip(string text)
    {
        var trimmed = text.Trim();
        return trimmed.Length <= MaxDetailLength ? trimmed : trimmed[..MaxDetailLength];
    }
}
