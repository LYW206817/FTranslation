using System.Text.Json;
using FastTranslation.Core;

namespace FastTranslation.Providers.QwenMt;

public sealed class QwenMtOptions
{
    internal const string DefaultBaseUrl = "https://dashscope.aliyuncs.com/compatible-mode/v1";

    public string BaseUrl { get; init; } = DefaultBaseUrl;
    public string Model { get; init; } = "qwen-mt-flash";
    public int TimeoutSeconds { get; init; } = 30;

    /// <summary>
    /// 每个请求都带的请求头。只有开发者网关需要：设备标识让按设备的每日额度记到真正
    /// 发出文本的那台设备上。DashScope 本身会忽略未知请求头，所以一个类同时服务两条链路。
    /// </summary>
    public IReadOnlyDictionary<string, string>? ExtraHeaders { get; init; }
}

/// <summary>
/// Qwen-MT 的文本适配器，使用兼容模式的聊天接口：
/// - 只发一条 user 消息；没有 system 消息
/// - translation_options 是顶层 JSON 字段（source_lang/target_lang，用英文语言名）
/// - 认证请求头形如 Authorization: Bearer key
/// </summary>
public sealed class QwenMtProvider : ITranslationProvider
{
    public const string ApiKeySecretName = "qwenmt-api-key";

    private readonly Func<string?>? _apiKeyAccessor;
    private readonly QwenMtOptions _options;
    private readonly QwenTransport _transport;

    public QwenMtProvider(Func<string?> apiKeyAccessor, QwenMtOptions? options = null, HttpClient? http = null)
    {
        _apiKeyAccessor = apiKeyAccessor;
        _options = options ?? new QwenMtOptions();
        _transport = new QwenTransport(QwenEndpoint.Text, http, _options.TimeoutSeconds, _options.ExtraHeaders);
    }

    public async Task<TranslationResult> TranslateAsync(TranslationRequest request, CancellationToken ct)
    {
        var started = Environment.TickCount64;
        if (request.Text.Length > TranslationRequest.MaxInputLength)
        {
            return Fail(request, TranslationError.ContentTooLong(request.Text.Length, TranslationRequest.MaxInputLength), started);
        }

        var apiKey = _apiKeyAccessor?.Invoke();
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            return Fail(request, new TranslationError(TranslationErrorCode.Authentication, "未配置 API Key"), started);
        }

        var ((translated, usage), error) = await _transport.PostAsync(
            BuildUri(), apiKey, BuildPayload(request), request.Workload, ReadTranslationAsync, ct).ConfigureAwait(false);
        if (error is not null) return Fail(request, error, started);
        if (translated is null) return Fail(request, TranslationError.InvalidResponse("content missing"), started);

        return new TranslationResult(
            request.Text, translated, request.SourceLanguage, request.TargetLanguage, request.Model,
            Environment.TickCount64 - started, FromCache: false) { Usage = usage };
    }

    internal string BuildUri()
    {
        var baseUrl = string.IsNullOrWhiteSpace(_options.BaseUrl) ? QwenMtOptions.DefaultBaseUrl : _options.BaseUrl.TrimEnd('/');
        return baseUrl + "/chat/completions";
    }

    internal static string BuildPayload(TranslationRequest request)
    {
        var payload = new
        {
            model = request.Model,
            stream = false,
            messages = new object[]
            {
                new { role = "user", content = request.Text },
            },
            translation_options = new
            {
                source_lang = request.SourceLanguage,
                target_lang = request.TargetLanguage,
            },
        };
        return JsonSerializer.Serialize(payload);
    }

    private static async Task<(string? Text, TokenUsage? Usage)> ReadTranslationAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
            var root = doc.RootElement;
            if (!root.TryGetProperty("choices", out var choices) || choices.GetArrayLength() == 0) return (null, null);
            if (!choices[0].TryGetProperty("message", out var message)
                || !message.TryGetProperty("content", out var content)) return (null, null);
            var text = content.ValueKind == JsonValueKind.String ? content.GetString() : null;
            if (string.IsNullOrWhiteSpace(text)) return (null, null);
            return (text, ReadUsage(root));
        }
        catch (JsonException)
        {
            return (null, null);
        }
    }

    /// <summary>
    /// 用量就带在同一个响应体里，读它不增加额外开销。字段缺失表示消费方保留自己的估算，
    /// 而不是上报一个编造的零。
    /// </summary>
    internal static TokenUsage? ReadUsage(JsonElement root)
    {
        if (!root.TryGetProperty("usage", out var usage) || usage.ValueKind != JsonValueKind.Object) return null;

        var input = ReadTokenCount(usage, "prompt_tokens");
        var output = ReadTokenCount(usage, "completion_tokens");
        return input is null && output is null ? null : new TokenUsage(input ?? 0, output ?? 0);
    }

    private static long? ReadTokenCount(JsonElement usage, string name) =>
        usage.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var count)
            ? count
            : null;

    private static TranslationResult Fail(TranslationRequest request, TranslationError error, long started) => new(
        request.Text, string.Empty, request.SourceLanguage, request.TargetLanguage, request.Model,
        Environment.TickCount64 - started, FromCache: false) { Error = error };

    public void Dispose() => _transport.Dispose();
}
