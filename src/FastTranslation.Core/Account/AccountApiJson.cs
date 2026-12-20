using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace FastTranslation.Core.Account;

/// <summary>账号与笔记共用 JSON 协议，不接管两条链路各自的代理、缓冲方式与超时诊断。</summary>
internal static class AccountApiJson
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    internal static void ConfigureRequest(HttpRequestMessage request, string? accessToken, object? body)
    {
        // 登录、续签和带身份的请求可复用同一连接池，身份只能附在本次请求上。
        if (body is not null) request.Content = JsonContent.Create(body, body.GetType(), options: JsonOptions);
        if (!string.IsNullOrWhiteSpace(accessToken))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        }
    }

    internal static AccountApiResult<TOut> Decode<TWire, TOut>(
        HttpResponseMessage response,
        string payload,
        Func<TWire, TOut> map,
        Func<string?, AccountErrorCode?> mapError)
        where TWire : class
        where TOut : class
    {
        if (!response.IsSuccessStatusCode)
        {
            // 先按接口解释业务码。网关可能只返回 HTTP 状态，或返回根本不是 JSON 的错误页。
            var error = mapError(ReadErrorCode(payload)) ?? MapStatus(response.StatusCode);
            return AccountApiResult<TOut>.Fail(error);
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

    private static AccountErrorCode MapStatus(HttpStatusCode status) => status switch
    {
        HttpStatusCode.Unauthorized => AccountErrorCode.Unauthorized,
        HttpStatusCode.TooManyRequests => AccountErrorCode.RateLimited,
        HttpStatusCode.Forbidden => AccountErrorCode.AccountDisabled,
        _ => AccountErrorCode.Server,
    };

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
            // 非 JSON 错误页没有业务码，交给调用方按 HTTP 状态处理。
            return null;
        }
    }
}
