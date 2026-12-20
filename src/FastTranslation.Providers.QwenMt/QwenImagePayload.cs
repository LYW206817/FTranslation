using System.Text.Json;

namespace FastTranslation.Providers.QwenMt;

internal static class QwenImagePayload
{
    internal static string PngDataUri(byte[] png) => "data:image/png;base64," + Convert.ToBase64String(png);

    // OCR 和译图共用 output 外壳。只把读出的字符串带出文档生命周期，具体字段由各自的协议决定。
    internal static bool TryReadOutput(string? json, Func<JsonElement, string?> readValue, out string value)
    {
        value = string.Empty;
        if (string.IsNullOrWhiteSpace(json)) return false;

        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("output", out var output)
                || output.ValueKind != JsonValueKind.Object) return false;

            var result = readValue(output);
            if (string.IsNullOrWhiteSpace(result)) return false;
            value = result;
            return true;
        }
        catch (JsonException)
        {
            // 非 JSON 和缺失字段都由调用方转换成各自的空结果提示。
            return false;
        }
    }
}
