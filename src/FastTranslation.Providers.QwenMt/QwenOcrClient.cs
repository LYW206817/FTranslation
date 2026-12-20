using System.Text.Json;
using FastTranslation.Core;

namespace FastTranslation.Providers.QwenMt;

public sealed class QwenOcrOptions
{
    internal const string DefaultBaseUrl = "https://dashscope.aliyuncs.com/api/v1/services/aigc/multimodal-generation/generation";

    public string BaseUrl { get; init; } = DefaultBaseUrl;

    public string Model { get; init; } = "qwen-vl-ocr";

    public int TimeoutSeconds { get; init; } = 60;

    /// <summary>只有开发者网关需要（X-FT-Device）；DashScope 会忽略未知请求头。</summary>
    public IReadOnlyDictionary<string, string>? ExtraHeaders { get; init; }
}

/// <summary>
/// qwen-vl-ocr 同步适配器。协议事实（与图片翻译同一条多模态链路，但返回文本而非图片）：
/// - 端点 multimodal-generation/generation，model=qwen-vl-ocr
/// - 不传 prompt 时默认行为就是「只输出图中文字」，这正是截图取词要的
/// - 成功响应 output.choices[0].message.content[0].text，没有需要再下载的远程资源
/// - 与图片翻译一样只重试一次（429/网络错误），因为配额紧张时狂重试只是排队
/// </summary>
public sealed class QwenOcrClient : IImageOcrProvider
{
    private readonly Func<string?>? _apiKeyAccessor;
    private readonly QwenOcrOptions _options;
    private readonly QwenTransport _transport;

    public QwenOcrClient(Func<string?> apiKeyAccessor, QwenOcrOptions? options = null, HttpClient? http = null)
    {
        _apiKeyAccessor = apiKeyAccessor;
        _options = options ?? new QwenOcrOptions();
        _transport = new QwenTransport(QwenEndpoint.Ocr, http, _options.TimeoutSeconds, _options.ExtraHeaders);
    }

    public async Task<ImageOcrResult> RecognizeAsync(ImageOcrRequest request, CancellationToken cancellationToken)
    {
        var started = Environment.TickCount64;
        // v250：失败时曾把系统启动后的计时值当成耗时。所有出口共用同一起点，重试等待也算在内。
        long ElapsedMs() => Environment.TickCount64 - started;

        if (request.PngBytes is not { Length: > 0 })
        {
            return ImageOcrResult.Failed(TranslationError.InvalidResponse("空图片"), ElapsedMs());
        }

        var apiKey = _apiKeyAccessor?.Invoke();
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            return ImageOcrResult.Failed(TranslationError.Authentication(), ElapsedMs());
        }

        var (body, error) = await _transport.PostAsync(
            BuildUri(), apiKey, BuildPayload(request, _options.Model), cancellationToken).ConfigureAwait(false);
        if (error is not null) return ImageOcrResult.Failed(error, ElapsedMs());

        // 成功响应没有文字可能只是图片本身无字，不当作网络错误重发。
        if (!TryReadText(body, out var text))
            return ImageOcrResult.Failed(TranslationError.InvalidResponse("图里没有识别到文字"), ElapsedMs());

        return new ImageOcrResult(text, ElapsedMs(), string.Empty);
    }

    private string BuildUri() =>
        string.IsNullOrWhiteSpace(_options.BaseUrl) ? QwenOcrOptions.DefaultBaseUrl : _options.BaseUrl.Trim();

    /// <summary>
    /// PNG 以 base64 data URI 放进 input.messages[0].content[0].image；不带 prompt 就是纯取字。
    /// 字段名是 <c>image</c>，不是 OpenAI 兼容格式的 <c>image_url</c>——后者会被 DashScope 直接拒成
    /// 400 `The item of content should be a message of a certain modal`(实测 2026-10-30)。
    /// </summary>
    internal static string BuildPayload(ImageOcrRequest request, string model) => JsonSerializer.Serialize(new
    {
        model,
        input = new
        {
            messages = new[]
            {
                new
                {
                    role = "user",
                    content = new object[]
                    {
                        new { image = QwenImagePayload.PngDataUri(request.PngBytes) },
                    },
                },
            },
        },
    });

    /// <summary>
    /// 成功响应是 output.choices[0].message.content[]，每个分片可能是
    /// <c>{"ocr_result":{"processed_text":"..."}}</c>（qwen-vl-ocr 实测形态）或 <c>{"text":"..."}</c>
    /// （OpenAI 兼容 / 普通 VL 模型），content 本身也可能是纯字符串。任何一层缺失都返回 false。
    /// </summary>
    internal static bool TryReadText(string? json, out string text) =>
        QwenImagePayload.TryReadOutput(json, ReadText, out text);

    private static string? ReadText(JsonElement output)
    {
        if (!output.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array
            || choices.GetArrayLength() == 0) return null;

        var first = choices[0];
        if (first.ValueKind != JsonValueKind.Object
            || !first.TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.Object
            || !message.TryGetProperty("content", out var content)) return null;
        if (content.ValueKind == JsonValueKind.String) return content.GetString()?.Trim();
        if (content.ValueKind != JsonValueKind.Array) return null;

        var parts = new List<string>();
        foreach (var part in content.EnumerateArray())
        {
            if (part.ValueKind == JsonValueKind.Object && ReadOcrText(part) is { } value) parts.Add(value);
        }
        return string.Join("\n", parts).Trim();
    }

    /// <summary>优先 ocr_result.processed_text，其次 text；都空则返回 null 让调用方跳过这个分片。</summary>
    private static string? ReadOcrText(JsonElement part)
    {
        var processed = part.TryGetProperty("ocr_result", out var ocr) && ocr.ValueKind == JsonValueKind.Object
            ? ReadNonBlank(ocr, "processed_text")
            : null;
        return processed ?? ReadNonBlank(part, "text");
    }

    private static string? ReadNonBlank(JsonElement part, string name) =>
        part.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            && value.GetString()?.Trim() is { Length: > 0 } text ? text : null;

    public void Dispose() => _transport.Dispose();
}
