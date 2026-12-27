using System.Text.RegularExpressions;

namespace FastTranslation.Core.Speech;

/// <summary>仅用于标准翻译。按原文判断切换和句尾，译文可能在每个短语后自行补句号。</summary>
internal static partial class StandardSpeechBoundary
{
    [GeneratedRegex(@"(?:^|,)\s*(?:(?:and|or|but|of|in|on|at|for|to|with|from|a|an|the)\s+){0,2}(?:the|an|a)\s+(?:(?:or|and)\s+)?(?<next>(?:a|an|the)\s+\p{L})",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex InterruptedStart();

    // 电影字幕与网关共用同一条原文边界。已配对的片段只接受开头的大写冠词，
    // 草稿预览才允许跳到文本中间的逗号后。返回原始 UTF-16 偏移，0 表示保留原样。
    internal static int InterruptedOpening(string text, bool preview = false)
    {
        var match = InterruptedStart().Match(text);
        if (!match.Success || !preview && match.Index != 0) return 0;
        int next = match.Groups["next"].Index;
        if (!preview && !char.IsAsciiLetterUpper(text[next])) return 0;
        var prefix = text.AsSpan(match.Index, next - match.Index);
        if (preview) prefix = prefix.TrimStart(',').Trim();
        if (IsInterruptedPrefix(prefix, text.AsSpan(next))) return next;
        return preview && match.Index > 0 && prefix is ("the" or "an" or "a")
            && !char.IsAsciiLetterUpper(text[next]) ? next : 0;
    }

    // 切点只判断左侧结构。实际省略送译文本时还需用右侧开头排除列举和变量。
    internal static bool IsInterruptedPrefix(ReadOnlySpan<char> prefix, ReadOnlySpan<char> opening = default)
    {
        Span<Range> words = stackalloc Range[4];
        int count = prefix.SplitAny(words, ReadOnlySpan<char>.Empty, StringSplitOptions.RemoveEmptyEntries);
        return count is 2 or 3 && prefix[words[0]] is "the" or "an" or "a"
            && prefix[words[1]] is "or" or "and"
            && (count == 2 || prefix[words[2]] is "the" or "an" or "a")
            && (opening.IsEmpty || !IsLetterChoice(prefix[words[0]], opening));
    }

    // a 和 A 可以是变量。冠词后直接接系动词或 can both 等复数谓语时，保留列举。
    private static bool IsLetterChoice(ReadOnlySpan<char> first, ReadOnlySpan<char> opening) =>
        first is "a" && opening.Length > 1 && opening[0] == 'A' && char.IsWhiteSpace(opening[1])
        || ArticleAsSubject().IsMatch(opening);

    [GeneratedRegex(@"^(?:the|an|a)\s+(?:is|are|was|were|(?:can|could|may|might|must|shall|should|will|would|have|had)\s+both)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ArticleAsSubject();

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
