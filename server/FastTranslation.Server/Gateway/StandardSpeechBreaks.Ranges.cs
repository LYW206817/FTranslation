namespace FastTranslation.Server.Gateway;

internal static partial class StandardSpeechBreaks
{
    private static readonly HashSet<string> OriginVerbs = new(StringComparer.OrdinalIgnoreCase)
    {
        "come", "comes", "came", "stem", "stems", "result", "results"
    };

    // 前面有充足的独立词组时，让 come from a … 等关系与后面的对比项一起译。
    // 只从原扫描已接受的切点里选，不倒推字符位置，也不猜粘词中缺了什么。
    private readonly record struct RangeOpening(int Before, int Cut)
    {
        internal static RangeOpening At(string text, int start, int between, int head, int origin)
        {
            if (head <= start) return default;
            var prefix = text.AsSpan(start, between - start).TrimEnd();
            var before = start + prefix.Length;
            // is between 的系词随下一段。in between、few and far between 仍沿用原切点。
            if (before > head)
                return PredicateStarts.GetAlternateLookup<ReadOnlySpan<char>>().Contains(text.AsSpan(head, before - head).TrimStart())
                    ? new(before, head) : default;
            if (LastWord(prefix).Equals("far", StringComparison.OrdinalIgnoreCase)) return default;
            if (origin <= start) return new(before, head);
            var lead = text.AsSpan(origin, before - origin);
            Span<Range> words = stackalloc Range[6];
            var count = lead.SplitAny(words, ReadOnlySpan<char>.Empty, StringSplitOptions.RemoveEmptyEntries);
            if (count is 4 or 5 && lead[words[count - 3]].Equals("from", StringComparison.OrdinalIgnoreCase)
                && IsArticle(lead[words[count - 2]])) return new(before, origin);
            return new(before, head);
        }
    }

    // 左右两项粘成一词时，末尾预留的三个词可能把切点推到 between 上。
    // 原帧先发完整前段。已读到第一项时，只保护紧邻的续写词或已有 and 并列证据的短词组。
    private static int RangeBoundary(string text, int start, int end, RangeOpening range, int growingAt, out int movedFrom)
    {
        movedFrom = start;
        if (range.Before <= start || range.Before > end || range.Cut >= end) return end;
        var left = text.AsSpan(range.Before, end - range.Before).Trim();
        if (!left.IsEmpty && !left.Equals("between", StringComparison.OrdinalIgnoreCase) && !(IsFirstItem(left)
            && (HasSecondItem(text.AsSpan(end).TrimStart()) || IsGrowingWord(text, end, growingAt)))) return end;
        movedFrom = end;
        return range.Cut;
    }

    // 主语已先发时，完整的两项也允许走原有补句号判定，避免把末词留成孤句。
    private static bool EndsWithRange(ReadOnlySpan<char> text)
    {
        int index = text.LastIndexOf("between", StringComparison.OrdinalIgnoreCase);
        if (index < 0 || index > 0 && !char.IsWhiteSpace(text[index - 1])) return false;
        var pair = text[index..];
        Span<Range> words = stackalloc Range[9]; // between、and 和两组至多三个词，多留一格检测溢出
        int count = pair.SplitAny(words, ReadOnlySpan<char>.Empty, StringSplitOptions.RemoveEmptyEntries);
        if (count is < 4 or > 8) return false;
        for (int i = count - 1; i >= 2; i--)
        {
            var word = pair[words[i]];
            if (word.Equals("and", StringComparison.OrdinalIgnoreCase))
                return count - i is >= 2 and <= 4 && IsFirstItem(pair[..words[i].Start])
                    && HasSecondItem(pair[words[i].Start..]);
            if (NextWord(word).Length != word.Length) return false;
        }
        return false;
    }

    private static bool IsGrowingWord(string text, int end, int growingAt)
    {
        if (growingAt <= end) return false;
        var prior = text.AsSpan(end, growingAt - end).TrimStart();
        return prior.Length >= 2 && NextWord(prior).Length == prior.Length;
    }

    private static bool HasSecondItem(ReadOnlySpan<char> right)
    {
        var link = NextWord(right);
        if (!link.Equals("and", StringComparison.OrdinalIgnoreCase)
            || right.Length == link.Length || !char.IsWhiteSpace(right[link.Length])) return false;
        var next = NextWord(right[link.Length..]);
        return !next.IsEmpty && !next.Equals("then", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsFirstItem(ReadOnlySpan<char> left)
    {
        Span<Range> words = stackalloc Range[5];
        int count = left.SplitAny(words, ReadOnlySpan<char>.Empty, StringSplitOptions.RemoveEmptyEntries);
        if (count is < 2 or > 4 || !left[words[0]].Equals("between", StringComparison.OrdinalIgnoreCase)) return false;
        for (int i = 1; i < count; i++)
        {
            var word = left[words[i]];
            if (word.Equals("and", StringComparison.OrdinalIgnoreCase)
                || word.Equals("or", StringComparison.OrdinalIgnoreCase) || NextWord(word).Length != word.Length) return false;
        }
        return true;
    }
}
