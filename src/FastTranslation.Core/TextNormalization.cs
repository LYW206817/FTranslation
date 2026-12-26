using System.Globalization;
using System.Text;

namespace FastTranslation.Core;

public static class TextNormalization
{
    /// <summary>压缩空白/格式字符并去掉首尾空白；没有可翻译内容时返回空串。</summary>
    public static string Normalize(string input)
    {
        if (string.IsNullOrEmpty(input)) return string.Empty;
        var sb = new StringBuilder(input.Length);
        var pendingSpace = false;
        foreach (var ch in input)
        {
            if (IsDropChar(ch)) continue;
            if (char.IsWhiteSpace(ch) || IsSpaceLike(ch))
            {
                pendingSpace = sb.Length > 0;
                continue;
            }
            if (pendingSpace) { sb.Append(' '); pendingSpace = false; }
            sb.Append(ch);
        }
        return sb.ToString().TrimEnd();
    }

    public static bool IsMeaningful(string normalized) => normalized.Length > 0 && normalized.Any(c => !char.IsPunctuation(c));

    private static bool IsDropChar(char c) => char.GetUnicodeCategory(c) switch
    {
        UnicodeCategory.Format => true,          // Cf：ZWJ/BOM/软连字符等标记
        UnicodeCategory.Control => c is '\r' or '\n' or '\t' ? false : true,
        UnicodeCategory.Surrogate => false,
        UnicodeCategory.PrivateUse => true,
        _ => false,
    };

    private static bool IsSpaceLike(char c) => char.GetUnicodeCategory(c) is
        UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator or UnicodeCategory.SpaceSeparator
        && c != '\u00A0'; // 保留 NBSP 的原义吗？还是当空格丢掉：其实按空格处理
}

public static class LanguagePolicy
{
    /// <summary>推断目标语言：中文占主导的文本译成英文，其余译成中文。</summary>
    public static string DetectTarget(string normalized, string userPreference)
    {
        if (userPreference != "auto") return userPreference;
        return IsChineseDominant(normalized) ? LanguageCatalog.EnglishCode : LanguageCatalog.ChineseCode;
    }

    // 英文产品名按词计数，避免一个长标识符压过整句中文。仅对汉字与英文的混排调整方向。
    internal static bool IsChineseDominant(string text)
    {
        var cjk = 0;
        var letters = 0;
        var words = 0;
        var lastHan = -1;
        var mixedOnly = true;
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (!char.IsLetter(ch)) continue;
            letters++;
            if (char.IsAsciiLetter(ch))
            {
                if (i == 0 || !char.IsAsciiLetterOrDigit(text[i - 1])) words++;
                continue;
            }
            var isCjk = IsCjk(ch);
            if (isCjk) cjk++;
            if (isCjk && ch is not (>= '\u3040' and <= '\u30FF')) lastHan = i;
            else mixedOnly = false;
        }
        if (cjk == 0) return false;
        if (cjk * 2 >= letters) return true;
        if (!mixedOnly || words == 0) return false;
        // 英文短问句里也可能只嵌入一个中文术语。已有足够的外语特征词时仍按外语处理。
        if (cjk >= 2) return cjk > words && (words == 1 || !SourceLanguageDetector.DetectLatin(text, forCard: true).IsConfident);

        // “组件名 与 组件名”只有一个汉字，连接词两边都应有实际名称。
        return words == 2 && text[lastHan] is '与' or '和' or '及' or '或'
            && text.AsSpan(0, lastHan).TrimEnd() is [.., var left] && char.IsAsciiLetterOrDigit(left)
            && text.AsSpan(lastHan + 1).TrimStart() is [var right, ..] && char.IsAsciiLetter(right);
    }

    public static bool IsCjk(char c) => c is >= '\u4E00' and <= '\u9FFF'
        or >= '\u3400' and <= '\u4DBF'
        or >= '\uF900' and <= '\uFAFF'
        or >= '\u3040' and <= '\u30FF'; // 假名归入「不译成中文」的边界情况——只用于计算 CJK 占比

    public static (string Source, string Target) Resolve(string sourcePreference, string targetPreference, string normalized)
    {
        var target = DetectTarget(normalized, targetPreference);
        // 用户指定了目标语言时，源语言无从推断：英文文本 + 目标日语若硬发 Chinese，
        // 请求方向与原文相反，qwen-mt 会按中文处理英文输入。只有「自动目标」的中英互译
        // 才能由目标语言反推源语言。
        var source = sourcePreference != "auto"
            ? sourcePreference
            : targetPreference == "auto"
                ? (target == LanguageCatalog.ChineseCode ? LanguageCatalog.EnglishCode : LanguageCatalog.ChineseCode)
                : "auto";
        return (source, target);
    }
}
