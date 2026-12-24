using FastTranslation.Core.Speech;

namespace FastTranslation.Server.Gateway;

/// <summary>只在连续两份不同的识别快照都支持的边界切分，返回原文的 UTF-16 结束位置。</summary>
internal static class StandardSpeechBreaks
{
    private const int MinClauseLetters = 6;
    private const int MinClauseIdeographs = 3;
    private const int PhraseWords = 8;
    private const int PhraseIdeographs = 16;
    private const int MaxPreviewWords = 14;
    private const int MaxPreviewIdeographs = 24;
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
    private static readonly HashSet<string> QuestionVerbs = new(StringComparer.OrdinalIgnoreCase)
    {
        "have", "need", "want", "use", "know", "get", "like", "think", "speak", "work"
    };
    // 能否在本帧发送沿用原有尾词规则。新增的从句和谓语偏好只用来选更早的切点，
    // 不能把原本可以翻译的第八个词（如 although）变成必须继续等待的条件。
    private static readonly HashSet<string> Connectors = new(StringComparer.OrdinalIgnoreCase)
    {
        "a", "an", "the", "and", "or", "but", "because", "if", "that", "when", "where", "which", "who",
        "at", "by", "in", "on", "to", "of", "for", "from", "with", "into", "as", "is", "are", "was", "were"
    };

    internal static int Find(ReadOnlySpan<char> previousTail, string current, int start, int pausedWord = 0)
    {
        // v262：等 sentence_end 会让连续旁白十几秒没有译文。两帧的公共前缀可能停在半个单词、
        // 小数点或代理对中间；用当前帧确认边界，不把末尾仍会改写的半词送去翻译。
        var tail = current.AsSpan(start);
        var common = StablePrefixLength(previousTail, tail);
        if (common == 0 || common == previousTail.Length && common == tail.Length) return start;
        var stableEnd = start + common;
        var boundary = FindBoundary(current, start, stableEnd, common == previousTail.Length);
        if (boundary <= start || current[boundary - 1] != ',' || pausedWord <= boundary || pausedWord > stableEnd)
            return boundary;
        // 只比较边界后的冠词，单字母 a 在下一帧可能改为句首 A。其他修订仍严格匹配。
        return IsInterruptedTail(current.AsSpan(boundary, pausedWord - boundary),
            previousTail[(pausedWord - start)..], current.AsSpan(pausedWord)) ? pausedWord : boundary;
    }

    // 短暂静音本身不能证明切片。逗号后只有未说完的虚词，且静音后出现新的冠词，
    // 才把这段残句留在前一次请求里。只移动已稳定的切点，不删除、重写或单独翻译残词。
    private static bool IsInterruptedTail(ReadOnlySpan<char> tail, ReadOnlySpan<char> previous, ReadOnlySpan<char> current)
    {
        var article = OpeningArticle(current);
        if (article.IsEmpty) return false;
        var connectors = Connectors.GetAlternateLookup<ReadOnlySpan<char>>();
        tail = tail.Trim();
        // 静音处的 or / and 有时先跟下句粘成一个词，之后才被拆开。只在逗号后
        // 是残缺的“冠词 + 连词”、停顿词已稳定、右侧改成大写冠词时接受这一修订。
        var sameOpening = article.Equals(OpeningArticle(previous), StringComparison.OrdinalIgnoreCase);
        if (IsArticleAndConjunction(tail))
            return sameOpening || (!previous.IsEmpty && char.IsAsciiLetterLower(previous[0])
                && char.IsAsciiLetterUpper(article[0]));
        if (!sameOpening) return false;
        for (int i = 0; i < 3; i++)
        {
            var word = NextWord(tail);
            if (!connectors.Contains(word)) return false;
            if (word.Length == tail.Length) return IsArticle(word);
            tail = tail[word.Length..].TrimStart();
        }
        return false;

        static ReadOnlySpan<char> OpeningArticle(ReadOnlySpan<char> text)
        {
            if (text.IsEmpty || !char.IsWhiteSpace(text[0])) return default;
            text = text.TrimStart();
            var word = NextWord(text);
            return IsArticle(word) && text.Length > word.Length && char.IsWhiteSpace(text[word.Length])
                ? word : default;
        }
    }

    internal static bool IsArticleAndConjunction(ReadOnlySpan<char> tail)
    {
        tail = tail.Trim();
        var head = NextWord(tail);
        var rest = tail[head.Length..].TrimStart();
        return IsArticle(head) && (rest.Equals("or", StringComparison.OrdinalIgnoreCase)
            || rest.Equals("and", StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsArticle(ReadOnlySpan<char> word) => word.Equals("a", StringComparison.OrdinalIgnoreCase)
        || word.Equals("an", StringComparison.OrdinalIgnoreCase) || word.Equals("the", StringComparison.OrdinalIgnoreCase);

    private static int FindBoundary(string current, int start, int limit, bool coversPrevious)
    {
        int letters = 0, ideographs = 0, words = 0, clause = start, fallback = start, wordStart = start;
        int head = start, firstFallback = start;
        int wordLimit = BeforeTrailingWords(current.AsSpan(start)) + start;
        var interruption = QuestionInterruption(current.AsSpan(start));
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
            if (i - start == interruption) continue;

            // 快照积压时不让后面的停顿吞掉整段。优先取已有停顿或从句边界，
            // 否则用首个完整词组。保留剩余原文给下一次短译或终稿。
            if (firstFallback > start && (words > MaxPreviewWords || ideographs > MaxPreviewIdeographs))
            {
                if (clause > start) return clause;
                return head > start && head <= fallback ? head : firstFallback;
            }
            // 确认的短句（如 Go!）不受弱停顿字数限制，句末引号跟随本句。
            if (StandardSpeechBoundary.IsStop(c))
            {
                if (letters > 0 && IsBreak(current, i, next))
                    return StandardSpeechBoundary.AfterStop(current.AsSpan(0, limit), i);
                continue;
            }
            if (letters < MinClauseLetters && ideographs < MinClauseIdeographs) continue;
            // v264：插入语两端的逗号可能夹在主语和谓语之间。有更早停顿就用它，不等补帧。
            if (IsBreak(current, i, next))
            {
                // v265：系统音频没有切视频事件。只认稳定的句末或引语起点，不能让下一段的逗号
                // 把新开场再拖回上一句；不凭人名大写猜测换片，也不删掉被打断的尾词。
                if (IsSentenceBoundary(current.AsSpan(0, i + 1), current.AsSpan(i + 1, limit - i - 1))) return i + 1;
                if (c != ',' || clause == start || !IsContinuation(current.AsSpan(i + 1))) clause = i + 1;
            }
            // 没有标点时按完整词组兜底；优先采用自然停顿，不硬截一个过长的单词。
            if (ideographs >= PhraseIdeographs && IsIdeograph(c) && IsIdeograph(next))
                fallback = i + 1;
            else if (words >= MinHeadWords && i < wordLimit && char.IsWhiteSpace(next) && char.IsLetterOrDigit(c)
                && i - start > interruption
                && !Connectors.GetAlternateLookup<ReadOnlySpan<char>>().Contains(current.AsSpan(wordStart, i + 1 - wordStart)))
            {
                if (words >= PhraseWords) fallback = i + 1;
                if (ClauseOpeners.GetAlternateLookup<ReadOnlySpan<char>>().Contains(NextWord(current.AsSpan(i + 1))))
                    head = i + 1;
            }
            if (firstFallback == start && fallback > start) firstFallback = fallback;
        }
        // 词已经在两帧里出现，问号或逗号可能晚一帧才补上。只送已稳定的词，
        // 由 MatchBoundary 接上标点，避免误把新标点或下一句话也当作稳定原文。
        if (coversPrevious && limit < current.Length && words <= MaxPreviewWords &&
            char.IsAsciiLetter(current[limit - 1]))
        {
            if (current[limit] is '?' or '!') return limit;
            if (clause == start && fallback == start &&
                (start == 0 || StandardSpeechBoundary.EndsSentence(current.AsSpan(0, start))) &&
                IsOpeningBoundary(current.AsSpan(start, limit - start), current.AsSpan(limit), words, wordStart - start))
                return limit;
        }
        if (clause > start)
            return coversPrevious && current[clause - 1] is (',' or '，') && HasNewFullStop(current, limit)
                ? limit : clause;
        // v264：按词数硬切可能把关系从句的主语留在上段、系词挤到下段。在原本能发短译的
        // 同一帧退到从句之前，不降低稳定阈值，不改变终稿补译或另加等待。
        return head > start && head < fallback ? head : fallback;
    }

    private static bool IsOpeningBoundary(ReadOnlySpan<char> prefix, ReadOnlySpan<char> next, int words, int lastWord)
    {
        if (words < 3 || Connectors.GetAlternateLookup<ReadOnlySpan<char>>().Contains(prefix[lastWord..]))
            return false;
        var clauses = ClauseOpeners.GetAlternateLookup<ReadOnlySpan<char>>();
        // 引导从句结束后出现明确的主句。普通名词后的逗号仍可能只是插入语。
        if (next[0] == ',')
            return next.Length > 2 && char.IsWhiteSpace(next[1]) && clauses.Contains(NextWord(prefix))
                && !NextWord(next[1..]).IsEmpty;
        if (words < MinHeadWords || !char.IsWhiteSpace(next[0])) return false;
        var word = NextWord(next);
        return clauses.Contains(word) || word.Equals("without", StringComparison.OrdinalIgnoreCase);
    }

    // 识别器有时在一般疑问句的名词主语后误补句点。只处理同一快照内已看到原形谓语的短问句，
    // 不跨发言拼接，也不吞问号、引号、数字或缩写。原始快照仍用于切片、全文及回改对齐。
    private static int QuestionInterruption(ReadOnlySpan<char> text)
    {
        var head = NextWord(text);
        if (!head.Equals("do", StringComparison.OrdinalIgnoreCase) &&
            !head.Equals("does", StringComparison.OrdinalIgnoreCase) &&
            !head.Equals("did", StringComparison.OrdinalIgnoreCase)) return -1;
        var stop = text.IndexOfAny('.', ',');
        if (stop < 0 || stop + 1 >= text.Length || !char.IsWhiteSpace(text[stop + 1])) return -1;
        var verbs = QuestionVerbs.GetAlternateLookup<ReadOnlySpan<char>>();
        var tail = text[(stop + 1)..];
        if (!verbs.Contains(NextWord(tail))) return -1;
        // 两条独立祈使句也可能分别以 Do 和 Have 开头。出现明确的非疑问句尾时保留原边界。
        var end = tail.IndexOfAny(".?!".AsSpan());
        if (end >= 0 && tail[end] != '?') return -1;

        var subject = text[..stop].TrimStart()[head.Length..].Trim();
        if (NextWord(subject).Equals("not", StringComparison.OrdinalIgnoreCase)) return -1;
        int words = 0;
        while (!subject.IsEmpty)
        {
            var word = NextWord(subject);
            if (word.IsEmpty || verbs.Contains(word) || ++words > 5) return -1;
            subject = subject[word.Length..].TrimStart();
        }
        return words >= 2 ? stop : -1;
    }

    internal static string TranslationInput(string text)
    {
        if (!text.EndsWith('?')) return text;
        int stop = QuestionInterruption(text);
        if (stop < 0) return text;
        var tail = text.AsSpan(stop + 1).TrimStart();
        return string.Concat(text.AsSpan(0, stop), " ", char.ToLowerInvariant(tail[0]).ToString(), tail[1..]);
    }

    private static bool HasNewFullStop(string text, int limit)
    {
        // v265：整句词已稳定，下一帧才补句号。若仍退到逗号，后半句会和下一段混译。
        // 只推进到两帧共有的末字，不抢译新增的标点、数值或下一句，缩写沿用原规则。
        if (limit >= text.Length || !char.IsLetter(text[limit - 1]) || text[limit] is not ('.' or '。'))
            return false;
        return IsBreak(text, limit, limit + 1 < text.Length ? text[limit + 1] : '\0');
    }

    internal static bool IsSentenceBoundary(ReadOnlySpan<char> prefix, ReadOnlySpan<char> tail)
    {
        if (StandardSpeechBoundary.EndsSentence(prefix)) return true;
        var pause = prefix[^1];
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
    // 增删替换，返回新快照中消耗的长度；词或数字改写返回 -1，等待稳定修订或终稿。
    internal static int MatchBoundary(ReadOnlySpan<char> text, ReadOnlySpan<char> phrase)
    {
        if (phrase.IsEmpty) return 0;
        phrase = IsPause(phrase[^1]) ? phrase[..^1] : StandardSpeechBoundary.WithoutFinalStop(phrase);
        int n = phrase.Length;
        if (n == 0 || StablePrefixLength(text, phrase) != n) return -1;
        if (n == text.Length) return n;

        char last = phrase[^1], next = text[n];
        // “12.”后补了小数位不是停顿；“plan”变成“planet”也不能只翻译“et”。
        if (StandardSpeechBoundary.IsStop(next))
        {
            int end = StandardSpeechBoundary.AfterStop(text, n);
            if (next == '.' && end == n + 1 && end < text.Length
                && !char.IsWhiteSpace(text[end]) && !IsIdeograph(text[end])) return -1;
            return end;
        }
        if (IsPause(next))
        {
            // 全角停顿符后可以直接接英文或数字；匹配必须和下方的切句规则一致。
            if (IsCjkPause(next) || n + 1 == text.Length || char.IsWhiteSpace(text[n + 1]) || IsIdeograph(text[n + 1]))
                return n + 1;
            return -1;
        }
        if (IsIdeograph(last) || IsIdeograph(next) || !char.IsLetterOrDigit(last)) return n;
        return char.IsLetterOrDigit(next) || next is '\'' or '’' or '-' ? -1 : n;

        static bool IsPause(char c) => c is ',' or ';' or ':' or '，' or '；' or '：';
    }

    private static bool IsCjkPause(char c) => c is '，' or '。' or '；' or '：';

    private static bool IsBreak(string text, int i, char next)
    {
        char c = text[i];
        if (!StandardSpeechBoundary.IsStop(c))
            return IsCjkPause(c) || c is '、' or '،' || c is (';' or ',' or ':') && char.IsWhiteSpace(next);
        if (c != '.') return true;
        int end = StandardSpeechBoundary.AfterStop(text, i);
        if (end == i + 1 && !char.IsWhiteSpace(next) && !IsIdeograph(next)) return false;
        // 数字标题需要看到下一词，避免把小数点当句号。
        if (i > 0 && char.IsAsciiDigit(text[i - 1]))
        {
            var tail = text.AsSpan(end).TrimStart();
            return !tail.IsEmpty && char.IsLetter(tail[0]);
        }
        return StandardSpeechBoundary.EndsSentence(text.AsSpan(0, i + 1));
    }

    private static bool IsIdeograph(char c) => c is >= '\u3400' and <= '\u9fff' or >= '\u3040' and <= '\u30ff';
}
