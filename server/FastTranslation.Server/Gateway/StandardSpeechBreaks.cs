namespace FastTranslation.Server.Gateway;

/// <summary>只在连续两份不同的识别快照都支持的边界切分，返回原文的 UTF-16 结束位置。</summary>
internal static class StandardSpeechBreaks
{
    private const int MinClauseLetters = 6;
    private const int MinClauseIdeographs = 3;
    private const int PhraseWords = 8;
    private const int PhraseIdeographs = 16;
    private const int LookaheadWords = 3;
    private const int MinHeadWords = 5;
    private static readonly HashSet<string> ClauseOpeners = new(StringComparer.OrdinalIgnoreCase)
    {
        "where", "when", "which", "who", "whose", "while", "because", "although", "unless", "until", "if"
    };
    private static readonly HashSet<string> PredicateStarts = new(StringComparer.OrdinalIgnoreCase)
    {
        "am", "is", "are", "was", "were", "has", "have", "had", "will", "would", "should", "shall",
        "can", "could", "may", "might", "must", "do", "does", "did"
    };
    // 能否在本帧发送沿用原有尾词规则。新增的从句和谓语偏好只用来选更早的切点，
    // 不能把原本可以翻译的第八个词（如 although）变成必须继续等待的条件。
    private static readonly HashSet<string> Connectors = new(StringComparer.OrdinalIgnoreCase)
    {
        "a", "an", "the", "and", "or", "but", "because", "if", "that", "when", "where", "which", "who",
        "at", "by", "in", "on", "to", "of", "for", "from", "with", "into", "as", "is", "are", "was", "were"
    };

    internal static int Find(ReadOnlySpan<char> previousTail, string current, int start)
    {
        // v262：等 sentence_end 会让连续旁白十几秒没有译文。两帧的公共前缀可能停在半个单词、
        // 小数点或代理对中间；用当前帧确认边界，不把末尾仍会改写的半词送去翻译。
        var tail = current.AsSpan(start);
        var common = StablePrefixLength(previousTail, tail);
        if (common == 0 || common == previousTail.Length && common == tail.Length) return start;
        return FindBoundary(current, start, start + common, common == previousTail.Length);
    }

    private static int FindBoundary(string current, int start, int limit, bool coversPrevious)
    {
        int letters = 0, ideographs = 0, words = 0, clause = start, fallback = start, wordStart = start;
        int head = start;
        int wordLimit = BeforeTrailingWords(current.AsSpan(start)) + start;
        bool inWord = false;
        for (int i = start; i < limit; i++)
        {
            char c = current[i];
            char next = i + 1 < current.Length ? current[i + 1] : '\0';
            if (char.IsLetterOrDigit(c))
            {
                if (IsIdeograph(c)) ideographs++;
                else if (!inWord)
                {
                    words++;
                    wordStart = i;
                }
                letters++;
                inWord = true;
            }
            if (char.IsWhiteSpace(c)) inWord = false;

            if (letters < MinClauseLetters && ideographs < MinClauseIdeographs) continue;
            // v264：插入语两端的逗号可能夹在主语和谓语之间。有更早停顿就用它，不等补帧。
            if (IsBreak(current, i, next))
            {
                // v265：系统音频没有切视频事件。只认稳定的句末或引语起点，不能让下一段的逗号
                // 把新开场再拖回上一句；不凭人名大写猜测换片，也不删掉被打断的尾词。
                if (IsSentenceBoundary(c, current.AsSpan(i + 1, limit - i - 1))) return i + 1;
                if (c != ',' || clause == start || !IsContinuation(current.AsSpan(i + 1))) clause = i + 1;
            }
            // 没有标点时按完整词组兜底；优先采用自然停顿，不硬截一个过长的单词。
            if (ideographs >= PhraseIdeographs && IsIdeograph(c) && IsIdeograph(next))
                fallback = i + 1;
            else if (words >= MinHeadWords && i < wordLimit && char.IsWhiteSpace(next) && char.IsLetterOrDigit(c)
                && !Connectors.GetAlternateLookup<ReadOnlySpan<char>>().Contains(current.AsSpan(wordStart, i + 1 - wordStart)))
            {
                if (words >= PhraseWords) fallback = i + 1;
                if (ClauseOpeners.GetAlternateLookup<ReadOnlySpan<char>>().Contains(NextWord(current.AsSpan(i + 1))))
                    head = i + 1;
            }
        }
        if (clause > start)
            return coversPrevious && current[clause - 1] is (',' or '，') && HasNewFullStop(current, limit)
                ? limit : clause;
        // v264：按词数硬切可能把关系从句的主语留在上段、系词挤到下段。在原本能发短译的
        // 同一帧退到从句之前，不降低稳定阈值，不改变终稿补译或另加等待。
        return head > start && head < fallback ? head : fallback;
    }

    private static bool HasNewFullStop(string text, int limit)
    {
        // v265：整句词已稳定，下一帧才补句号。若仍退到逗号，后半句会和下一段混译。
        // 只推进到两帧共有的末字，不抢译新增的标点、数值或下一句，缩写沿用原规则。
        if (limit >= text.Length || !char.IsLetter(text[limit - 1]) || text[limit] is not ('.' or '。'))
            return false;
        return IsBreak(text, limit, limit + 1 < text.Length ? text[limit + 1] : '\0');
    }

    internal static bool IsSentenceBoundary(char pause, ReadOnlySpan<char> tail)
    {
        if (pause is '.' or '!' or '?' or '。' or '！' or '？' or '؟') return true;
        var opening = tail.TrimStart();
        return pause is (',' or '，' or ':' or '：') && opening.Length > 1 && opening[0] is ('"' or '“' or '「');
    }

    private static bool IsContinuation(ReadOnlySpan<char> tail)
    {
        var word = NextWord(tail);
        return word.Equals("including", StringComparison.OrdinalIgnoreCase)
            || PredicateStarts.GetAlternateLookup<ReadOnlySpan<char>>().Contains(word);
    }

    private static ReadOnlySpan<char> NextWord(ReadOnlySpan<char> tail)
    {
        tail = tail.TrimStart();
        int end = 0;
        while (end < tail.Length && char.IsAsciiLetter(tail[end])) end++;
        return tail[..end];
    }

    private static int BeforeTrailingWords(ReadOnlySpan<char> text)
    {
        // 无标点时，最后几个词最容易被识别器回改，后续停顿也可能补上逗号。
        // 从最新帧末尾预留，不要求单次增量必须长到几个词（逐词返回也能推进）。
        int remaining = LookaheadWords;
        for (int i = text.Length - 1; i > 0; i--)
            if (char.IsWhiteSpace(text[i - 1]) && char.IsLetterOrDigit(text[i]) && --remaining == 0)
                return i - 1;
        return 0;
    }

    private static int StablePrefixLength(ReadOnlySpan<char> left, ReadOnlySpan<char> right)
    {
        // v264：标题改回普通句式时，ASR 常只调整英文单词首字母。若把它当成整段改写，
        // 已确认译文会阻塞后续短译。仅放宽普通单词的首字母，缩写、词中改字仍严格比较。
        int i = left.CommonPrefixLength(right);
        while (i + 1 < left.Length && i + 1 < right.Length
            && (i == 0 || char.IsWhiteSpace(left[i - 1]))
            && char.IsAsciiLetter(left[i]) && char.IsAsciiLetter(right[i])
            && char.ToLowerInvariant(left[i]) == char.ToLowerInvariant(right[i])
            && char.IsAsciiLetterLower(left[i + 1]) && left[i + 1] == right[i + 1])
        {
            i++;
            i += left[i..].CommonPrefixLength(right[i..]);
        }
        return i;
    }

    // v264：识别器会把标题冒号改成句号，或收回逗号。仅在真实短译片段末尾允许停顿符
    // 增删替换，返回新快照中消耗的长度；词或数字改写返回 -1，仍由终稿重译。
    internal static int MatchBoundary(ReadOnlySpan<char> text, ReadOnlySpan<char> phrase)
    {
        if (phrase.IsEmpty) return 0;
        if (IsPause(phrase[^1])) phrase = phrase[..^1];
        int n = phrase.Length;
        if (n == 0 || StablePrefixLength(text, phrase) != n) return -1;
        if (n == text.Length) return n;

        char last = phrase[^1], next = text[n];
        // “12.”后补了小数位不是停顿；“plan”变成“planet”也不能只翻译“et”。
        if (IsPause(next))
        {
            // 全角停顿符后可以直接接英文或数字；匹配必须和下方的切句规则一致。
            if (IsCjkPause(next) || n + 1 == text.Length || char.IsWhiteSpace(text[n + 1]) || IsIdeograph(text[n + 1]))
                return n + 1;
            return -1;
        }
        if (IsIdeograph(last) || IsIdeograph(next) || !char.IsLetterOrDigit(last)) return n;
        return char.IsLetterOrDigit(next) || next is '\'' or '’' or '-' ? -1 : n;

        static bool IsPause(char c) => IsCjkPause(c) || c is ',' or '.' or ';' or ':';
    }

    private static bool IsCjkPause(char c) => c is '，' or '。' or '；' or '：';

    private static bool IsBreak(string text, int i, char next)
    {
        char c = text[i];
        if (IsCjkPause(c) || c is '？' or '！' or '、' or '؟' or '،') return true;
        if (c is not ('.' or '?' or '!' or ';' or ',' or ':') || !char.IsWhiteSpace(next)) return false;
        if (c != '.') return true;
        // v264：数字结尾的标题也可以独立成句。要求句点后已有空白和下个词，避免截断小数。
        if (i > 0 && char.IsAsciiDigit(text[i - 1]))
        {
            var tail = text.AsSpan(i + 1).TrimStart();
            return !tail.IsEmpty && char.IsLetter(tail[0]);
        }
        // 句点在头衔、首字母和缩写里不代表停顿。
        int start = i;
        while (start > 0 && char.IsLetter(text[start - 1])) start--;
        return i - start > 1 && text[start..i].ToUpperInvariant() is not ("MR" or "MRS" or "MS" or "DR" or "PROF");
    }

    private static bool IsIdeograph(char c) => c is >= '\u3400' and <= '\u9fff' or >= '\u3040' and <= '\u30ff';
}
