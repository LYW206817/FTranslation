namespace FastTranslation.Core.Speech;

// v226：同传的语种码与文本翻译不同（如挪威语是 nb 而不是 no）。前后端共享这份协议表，避免界面能选而网关不认。
// 来源：https://help.aliyun.com/zh/model-studio/qwen3-5-livetranslate-flash-realtime 「支持的语种」。
internal static class LiveTargetCodes
{
    internal const string Default = "zh";

    internal static readonly string[] All =
    [
        Default, "en", "ja", "ko", "fr", "de", "es", "pt", "ru", "it", "yue", "ar",
        "hi", "th", "vi", "id", "ms", "tr", "nl", "pl", "sv", "da", "fi", "nb",
        "cs", "sk", "hu", "ro", "bg", "el", "he", "uk", "fa", "ur", "bn", "ml",
        "kn", "mr", "gu", "pa", "kk", "az", "hr", "bs", "sl", "lv", "et", "mk",
        "sw", "af", "ca", "gl", "is", "be", "fil", "ast", "ceb", "jv", "ky", "tg",
    ];

    internal static bool IsSupported(string? code) => All.Contains(code, StringComparer.Ordinal);
}
