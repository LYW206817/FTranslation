using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using FastTranslation.Server.Domain;

namespace FastTranslation.Server.Gateway;

public static partial class GatewayEndpoints
{
    private const int DefaultImageQuotaChars = 1_000;
    private const int OcrRequestOverheadTokens = 64;
    private const long ChatRequestOverheadTokens = 45;
    private static readonly string[] MaxTokenKeys = ["max_tokens", "max_completion_tokens"];
    // 未提供翻译选项时沿用旧请求的省略语义，不能向上游发送 translation_options: null。
    private static readonly JsonSerializerOptions ChatJsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    // v130: 绝对上限之外再按输入长度收紧。翻译输出通常与输入同量级，给 2 倍余量；
    // 极短文本至少留 64 token，否则「你好」这类请求会被自己的长度上限误杀。
    private const int OutputTokensPerInputChar = 2;
    private const int MinOutputTokenAllowance = 64;
    private const int MaxScreenshotSide = 8_192;
    private const int OcrOutputTokens = 4_096;
    private const int OcrTokenSide = 32;
    private static ReadOnlySpan<byte> PngSignature => [137, 80, 78, 71, 13, 10, 26, 10];

    // 额度与成本估算在校验通过时只算一次。发送必须延迟至持久化成功，不能在准备载荷时访问上游。
    private readonly record struct PreparedRequest(
        GatewayRoute Route, string Model, int QuotaChars, long EstimatedCostMicros, long FallbackInputTokens,
        Func<DashScopeGateway, Task<GatewayResponse>> SendAsync);

    private static (PreparedRequest Request, IResult? Error) PrepareChat(
        JsonElement root, GatewayOptions gateway, GatewayDiagnostics diagnostics)
    {
        var model = ReadString(root, "model") ?? string.Empty;
        var message = TryReadUserContent(root, out var content) && content.ValueKind == JsonValueKind.String
            ? content.GetString() : null;
        if (string.IsNullOrEmpty(message))
            return (default, Fail(diagnostics, StatusCodes.Status400BadRequest, "text_required"));
        if (message.Length > gateway.MaxRequestChars)
            return (default, Fail(diagnostics, StatusCodes.Status413PayloadTooLarge, "text_too_long"));
        if (!Pricing.IsChatModel(model))
            return (default, Fail(diagnostics, StatusCodes.Status400BadRequest, "model_not_allowed"));
        if (!TryReadMaxTokens(root, out var maxTokens))
            return (default, Fail(diagnostics, StatusCodes.Status400BadRequest, "body_invalid"));

        // v199: 省略长度时上游使用模型自身上限，因此也必须写入服务端算出的输出上限。
        var outputLimit = Math.Min(gateway.MaxOutputTokens,
            Math.Max(MinOutputTokenAllowance, message.Length * OutputTokensPerInputChar));
        if (maxTokens > outputLimit)
            return (default, Fail(diagnostics, StatusCodes.Status400BadRequest, "max_tokens_too_large"));
        var hasOptions = root.TryGetProperty("translation_options", out var options);
        if (hasOptions && options.ValueKind != JsonValueKind.Object)
            return (default, Fail(diagnostics, StatusCodes.Status400BadRequest, "body_invalid"));

        var inputBytes = Encoding.UTF8.GetByteCount(message);
        var chargeChars = message.Length;
        Dictionary<string, JsonElement>? allowed = null;
        if (hasOptions)
        {
            allowed = FilterTranslationOptions(options, out var glossaryChars);
            inputBytes += JsonSerializer.SerializeToUtf8Bytes(allowed).Length;
            chargeChars += glossaryChars;
        }

        var outputTokens = maxTokens > 0 ? maxTokens : outputLimit;
        var payload = new
        {
            model,
            messages = new[] { new { role = "user", content = message } },
            max_tokens = outputTokens,
            stream = false,
            translation_options = allowed,
        };
        return (new(GatewayRoute.Chat, model, Pricing.QuotaChars(model, chargeChars),
            Pricing.EstimateTextCostMicros(model, inputBytes, outputTokens), inputBytes + ChatRequestOverheadTokens,
            upstream => upstream.SendChatAsync(JsonSerializer.Serialize(payload, ChatJsonOptions), CancellationToken.None)), null);
    }

    private static Dictionary<string, JsonElement> FilterTranslationOptions(JsonElement options, out int glossaryChars)
    {
        glossaryChars = 0;
        var allowed = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var property in options.EnumerateObject())
        {
            var name = property.Name;
            var isGlossary = name is "terms" or "tm_list" or "domains";
            if (!isGlossary && name is not ("source_lang" or "target_lang")) continue;

            allowed.Add(name, property.Value);
            // v210: 与上游一同发送的术语按序列化字符数扣额，防止空字符串数组漏算；
            // 两个语种字段仅参与预算估算，不计入用户字符额度。
            if (isGlossary && property.Value.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
            {
                glossaryChars += JsonSerializer.Serialize(property.Value).Length;
            }
        }
        return allowed;
    }

    private static (PreparedRequest Request, IResult? Error) PrepareImage(
        JsonElement root, GatewayOptions gateway, GatewayDiagnostics diagnostics)
    {
        // 图片请求必须落到价目表里的图像模型；客户端省略时用图像默认，
        // 不能回落到 gateway.Model（那是文本模型）。
        var model = ReadString(root, "model") ?? Pricing.DefaultImageModel;
        if (!Pricing.IsImageModel(model))
        {
            return (default, Fail(diagnostics, StatusCodes.Status400BadRequest, "model_not_allowed"));
        }
        if (!root.TryGetProperty("input", out var input)
            || ReadString(input, "image_url") is not { } imageUrl || !TryReadPngSize(imageUrl, out _, out _))
        {
            return (default, Fail(diagnostics, StatusCodes.Status400BadRequest, "body_invalid"));
        }
        var payload = JsonSerializer.Serialize(new
        {
            model,
            input = new
            {
                image_url = imageUrl,
                source_lang = ReadString(input, "source_lang") ?? "auto",
                target_lang = ReadString(input, "target_lang"),
            },
        });

        // 图译按成功张数计费，不读取文本或 OCR 的 token 字段。
        return (new(GatewayRoute.Image, model, ScreenshotQuota(gateway), Pricing.ImageCostMicros(model), 0,
            upstream => upstream.SendImageAsync(payload, CancellationToken.None)), null);
    }

    private static (PreparedRequest Request, IResult? Error) PrepareOcr(
        JsonElement root, GatewayOptions gateway, GatewayDiagnostics diagnostics)
    {
        var configuredModel = string.IsNullOrWhiteSpace(gateway.OcrModel) ? "qwen-vl-ocr" : gateway.OcrModel.Trim();
        // 价目表和上游必须使用同一个模型，包括客户端没有显式填写的情况。
        var requestedModel = ReadString(root, "model");
        var model = requestedModel ?? configuredModel;
        if (requestedModel is { } requested
            && !Pricing.IsOcrModel(requested)
            && !string.Equals(requested, configuredModel, StringComparison.OrdinalIgnoreCase))
        {
            return (default, Fail(diagnostics, StatusCodes.Status400BadRequest, "model_not_allowed"));
        }
        if (ReadOcrImage(root) is not { } image || !TryReadPngSize(image, out var width, out var height))
        {
            return (default, Fail(diagnostics, StatusCodes.Status400BadRequest, "body_invalid"));
        }
        var payload = JsonSerializer.Serialize(new
        {
            model,
            input = new { messages = new[] { new { role = "user", content = new[] { new { image } } } } },
            parameters = new { max_tokens = OcrOutputTokens },
        });

        var quotaChars = ScreenshotQuota(gateway);
        // 视觉块按两边分别向上取整，另留固定请求开销；预留与缺失用量时的兜底复用同一估算。
        var estimatedInput = Math.Max(quotaChars, VisualBlocks(width) * VisualBlocks(height) + OcrRequestOverheadTokens);
        return (new(GatewayRoute.Ocr, model, quotaChars, Pricing.TextCostMicros(model, estimatedInput, OcrOutputTokens),
            estimatedInput, upstream => upstream.SendOcrAsync(payload, CancellationToken.None)), null);
    }

    private static int VisualBlocks(int pixels) => (pixels + OcrTokenSide - 1) / OcrTokenSide;

    // 截图翻译和 OCR 各占一次截图额度，但结算方式不同。
    private static int ScreenshotQuota(GatewayOptions gateway)
        => gateway.ImageQuotaChars > 0 ? gateway.ImageQuotaChars : DefaultImageQuotaChars;

    private static string? ReadString(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool TryReadUserContent(JsonElement root, out JsonElement content)
    {
        content = default;
        return root.ValueKind == JsonValueKind.Object && root.TryGetProperty("messages", out var messages)
            && messages.ValueKind == JsonValueKind.Array && messages.GetArrayLength() == 1
            && ReadString(messages[0], "role") == "user" && messages[0].TryGetProperty("content", out content);
    }

    private static string? ReadOcrImage(JsonElement root)
    {
        if (!root.TryGetProperty("input", out var input) || !TryReadUserContent(input, out var content)
            || content.ValueKind != JsonValueKind.Array || content.GetArrayLength() != 1)
        {
            return null;
        }
        return ReadString(content[0], "image") ?? ReadString(content[0], "image_url");
    }

    private static bool TryReadPngSize(string value, out int width, out int height)
    {
        width = height = 0;
        const string prefix = "data:image/png;base64,";
        Span<byte> header = stackalloc byte[24];
        if (!value.StartsWith(prefix, StringComparison.Ordinal) || value.Length < prefix.Length + 32
            || !Convert.TryFromBase64Chars(value.AsSpan(prefix.Length, 32), header, out var written)
            || written != header.Length || !header[..8].SequenceEqual(PngSignature)
            || !header[12..16].SequenceEqual("IHDR"u8))
        {
            return false;
        }
        // 只读头部即可估算预算，无需在服务端解码整幅大图。
        width = BinaryPrimitives.ReadInt32BigEndian(header[16..20]);
        height = BinaryPrimitives.ReadInt32BigEndian(header[20..24]);
        return width is > 0 and <= MaxScreenshotSide && height is > 0 and <= MaxScreenshotSide;
    }

    private static bool TryReadMaxTokens(JsonElement root, out int tokens)
    {
        tokens = 0;
        foreach (var name in MaxTokenKeys)
        {
            if (!root.TryGetProperty(name, out var value))
            {
                continue;
            }
            if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var count) || count < 0)
            {
                return false;
            }
            tokens = Math.Max(tokens, count);
        }
        return true;
    }
}
