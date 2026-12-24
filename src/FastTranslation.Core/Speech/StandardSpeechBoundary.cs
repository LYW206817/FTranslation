namespace FastTranslation.Core.Speech;

/// <summary>仅用于标准翻译。按原文判断句尾，译文可能在每个短语后自行补句号。</summary>
internal static class StandardSpeechBoundary
{
    internal static bool IsStop(char c) => c is '.' or '?' or '!' or '。' or '？' or '！' or '؟';

    private static bool IsCloser(char c) =>
        c is '"' or '\'' or '”' or '’' or '」' or '』' or '»' or '）' or ')' or ']' or '】' or '》' or '}';

    // 连续的问叹号、后引号和右括号跟随前一句。调用方只传已稳定的原文范围。
    internal static int AfterStop(ReadOnlySpan<char> text, int index)
    {
        int end = index + 1;
        while (end < text.Length && IsStop(text[end])) end++;
        while (end < text.Length && IsCloser(text[end])) end++;
        return end;
    }

    internal static ReadOnlySpan<char> WithoutFinalStop(ReadOnlySpan<char> phrase)
    {
        var core = WithoutClosers(phrase);
        if (core.IsEmpty || !IsStop(core[^1])) return phrase;
        while (!core.IsEmpty && IsStop(core[^1])) core = core[..^1];
        return core;
    }

    private static ReadOnlySpan<char> WithoutClosers(ReadOnlySpan<char> text)
    {
        while (!text.IsEmpty && IsCloser(text[^1])) text = text[..^1];
        return text;
    }

    internal static bool EndsSentence(ReadOnlySpan<char> text)
    {
        text = WithoutClosers(text.TrimEnd());
        if (text.IsEmpty || !IsStop(text[^1])) return false;
        if (text[^1] != '.') return true;

        // 英文头衔和单个首字母（包括 U.S.）不单独成句。
        int end = text.Length - 1;
        if (end == 0) return false;
        if (!char.IsAsciiLetter(text[end - 1])) return true;
        int start = end - 1;
        while (start > 0 && char.IsAsciiLetter(text[start - 1])) start--;
        var word = text[start..end];
        return word.Length > 1 && !word.Equals("Mr", StringComparison.OrdinalIgnoreCase)
            && !word.Equals("Mrs", StringComparison.OrdinalIgnoreCase)
            && !word.Equals("Ms", StringComparison.OrdinalIgnoreCase)
            && !word.Equals("Dr", StringComparison.OrdinalIgnoreCase)
            && !word.Equals("Prof", StringComparison.OrdinalIgnoreCase);
    }
}
