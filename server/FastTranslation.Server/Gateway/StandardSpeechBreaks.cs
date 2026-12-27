using FastTranslation.Core.Speech;

namespace FastTranslation.Server.Gateway;

/// <summary>只在连续两份不同的识别快照都支持的边界切分，返回原文的 UTF-16 结束位置。</summary>
internal static partial class StandardSpeechBreaks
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
    private static readonly HashSet<string> Possessives = new(StringComparer.OrdinalIgnoreCase)
    {
        "my", "your", "his", "her", "its", "our", "their"
    };
    private static readonly HashSet<string> PairedOpeners = new(StringComparer.OrdinalIgnoreCase)
    {
        "between", "both", "either", "neither", "whether"
    };
    // 能否在本帧发送沿用原有尾词规则。新增的从句和谓语偏好只用来选更早的切点，
    // 不能把原本可以翻译的第八个词（如 although）变成必须继续等待的条件。
    private static readonly HashSet<string> Connectors = new(StringComparer.OrdinalIgnoreCase)
    {
        "a", "an", "the", "and", "or", "but", "because", "if", "that", "when", "where", "which", "who",
        "at", "by", "in", "on", "to", "of", "for", "from", "with", "into", "as", "is", "are", "was", "were"
    };

    internal static int Find(ReadOnlySpan<char> previousTail, string current, int start, int pausedWord = 0) =>
        Find(previousTail, current, start, pausedWord, out _);

    internal static int Find(ReadOnlySpan<char> previousTail, string current, int start, int pausedWord, out int movedFrom)
    {
        movedFrom = start;
        // v262：等 sentence_end 会让连续旁白十几秒没有译文。两帧的公共前缀可能停在半个单词、
        // 小数点或代理对中间；用当前帧确认边界，不把末尾仍会改写的半词送去翻译。
        var tail = current.AsSpan(start);
        var common = StablePrefixLength(previousTail, tail);
        if (common == 0 || common == previousTail.Length && common == tail.Length) return start;
        var stableEnd = start + common;
        var openingConfirmed = common == previousTail.Length
            || IsRepairedClauseJoin(tail[..common], previousTail[common..], tail[common..]);
        var boundary = FindBoundary(current, start, stableEnd, openingConfirmed, out movedFrom);
        if (boundary <= start || current[boundary - 1] != ',' || pausedWord <= boundary || pausedWord > stableEnd)
            return boundary;
        // 只比较边界后的冠词，单字母 a 在下一帧可能改为句首 A。其他修订仍严格匹配。
        var fragment = current.AsSpan(boundary, pausedWord - boundary);
        if (!IsInterruptedTail(fragment,
            previousTail[(pausedWord - start)..], current.AsSpan(pausedWord))) return boundary;
        // 冠词加连词后面可能只来了一个词。先按原时机送到逗号，下一片内容
        // 到齐后再决定是否跳过残词，避免上一句提前多译出“或者”。
        if (!StandardSpeechBoundary.IsInterruptedPrefix(fragment)) return pausedWord;
        movedFrom = pausedWord;
        return boundary;
    }

    private static bool IsGreetingBeforeIntroduction(ReadOnlySpan<char> greeting, ReadOnlySpan<char> tail)
    {
        var first = NextWord(greeting);
        if (!first.Equals("hi", StringComparison.OrdinalIgnoreCase)
            && !first.Equals("hey", StringComparison.OrdinalIgnoreCase)
            && !first.Equals("hello", StringComparison.OrdinalIgnoreCase)) return false;
        tail = tail.TrimStart();
        var pronoun = NextWord(tail);
        var rest = tail[pronoun.Length..].TrimStart();
        if (!rest.IsEmpty && rest[0] is '\'' or '’') rest = rest[1..];
        var verb = NextWord(rest);
        if (pronoun.Equals("i", StringComparison.OrdinalIgnoreCase))
            return verb.Equals("m", StringComparison.OrdinalIgnoreCase) || Matches(verb, rest, "am");
        if (pronoun.Equals("it", StringComparison.OrdinalIgnoreCase))
            return verb.Equals("s", StringComparison.OrdinalIgnoreCase) || Matches(verb, rest, "is");
        return pronoun.Equals("my", StringComparison.OrdinalIgnoreCase)
            && Matches(verb, rest, "name");

        // 识别帧可能停在半词。只有帧尾允许前缀匹配，看到词界即按完整词判断。
        static bool Matches(ReadOnlySpan<char> word, ReadOnlySpan<char> rest, ReadOnlySpan<char> expected) =>
            word.Length == rest.Length ? expected.StartsWith(word, StringComparison.OrdinalIgnoreCase)
                : word.Equals(expected, StringComparison.OrdinalIgnoreCase);
    }

    // 短暂静音本身不能证明切片。逗号后只有未说完的虚词，且静音后出现新的冠词，
    // 才确认中断。只判断已稳定的切点，不删除、重写或单独翻译残词。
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

    private static int FindBoundary(string current, int start, int limit, bool openingConfirmed, out int movedFrom)
    {
        movedFrom = start;
        int letters = 0, ideographs = 0, words = 0, clause = start, fallback = start, wordStart = start;
        int head = start, origin = start;
        var range = default(RangeOpening);
        var firstFallback = (End: start, Range: range);
        var growingAt = openingConfirmed && limit < current.Length && char.IsAsciiLetter(current[limit - 1])
            && char.IsAsciiLetter(current[limit]) ? limit : 0;
        var cuts = new WordCuts(start, start, start);
        int wordLimit = BeforeTrailingWords(current.AsSpan(start)) + start;
        var interruption = QuestionInterruption(current.AsSpan(start));
        bool inWord = false, introduction = false;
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
            if (firstFallback.End > start && (words > MaxPreviewWords || ideographs > MaxPreviewIdeographs))
            {
                if (clause > start) return clause;
                if (head > start && head <= fallback) return head;
                return RangeBoundary(current, start, firstFallback.End, firstFallback.Range, growingAt, out movedFrom);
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
                // 问候语单独送译会让姓名失去语境。仅跳过弱逗号，较长开场仍可在本帧按词组送译。
                if (c == ',' && words <= 2 && IsGreetingBeforeIntroduction(current.AsSpan(start, i - start), current.AsSpan(i + 1)))
                {
                    introduction = true;
                    continue;
                }
                if (c != ',' || clause == start || !IsContinuation(current.AsSpan(i + 1))) clause = i + 1;
            }
            // 没有标点时按完整词组兜底；优先采用自然停顿，不硬截一个过长的单词。
            if (ideographs >= PhraseIdeographs && IsIdeograph(c) && IsIdeograph(next))
                fallback = i + 1;
            else if (i < wordLimit && char.IsWhiteSpace(next) && char.IsLetterOrDigit(c)
                && i - start > interruption
                && !Connectors.GetAlternateLookup<ReadOnlySpan<char>>().Contains(current.AsSpan(wordStart, i + 1 - wordStart)))
            {
                var word = current.AsSpan(wordStart, i + 1 - wordStart);
                var following = NextWord(current.AsSpan(i + 1));
                // 词数达到兜底阈值时保留 in their twenties、all the time 等词组。
                // 本帧即可送出前面的完整词，不等待新快照或翻译仍在变化的尾词。
                if (word.Equals("between", StringComparison.OrdinalIgnoreCase))
                    range = RangeOpening.At(current, start, wordStart, cuts.Head, origin);
                if (following.Equals("from", StringComparison.OrdinalIgnoreCase)
                    && OriginVerbs.GetAlternateLookup<ReadOnlySpan<char>>().Contains(word))
                    origin = cuts.BeforePredicate(current);
                if (!StartsPhrase(word, following)) cuts = cuts.Advance(word, words, i + 1);
                // 三个预留词包含 between 时，扫描可能到不了它。只认两帧共有的完整关系词。
                if (cuts.Head == i + 1 && origin > start && following.Equals("between", StringComparison.OrdinalIgnoreCase)
                    && current.AsSpan(i + 1, limit - i - 1).TrimStart().StartsWith(following, StringComparison.Ordinal))
                    range = RangeOpening.At(current, start, i + 1, cuts.Head, origin);
                if (words >= PhraseWords) fallback = cuts.Complete;
                if (words >= MinHeadWords && ClauseOpeners.GetAlternateLookup<ReadOnlySpan<char>>().Contains(following))
                    head = i + 1;
            }
            if (firstFallback.End == start && fallback > start) firstFallback = (fallback, range);
        }
        // 词已经在两帧里出现，标点可能晚一帧才补上。只送已稳定的词，
        // 由 MatchBoundary 接上标点，避免误把新标点或下一句话也当作稳定原文。
        if (openingConfirmed && limit < current.Length && words <= MaxPreviewWords)
        {
            if (char.IsAsciiLetter(current[limit - 1]) && current[limit] is '?' or '!') return limit;
            if (clause == start && (fallback == start || head == start) && limit - start != interruption &&
                (start == 0 || StandardSpeechBoundary.EndsSentence(current.AsSpan(0, start))
                    || fallback > start && current[limit] == '.' && EndsWithRange(current.AsSpan(start, limit - start))) &&
                CanFinishOpening(current, start, limit, words, wordStart, fallback, cuts.Earlier))
            {
                movedFrom = fallback;
                return limit;
            }
        }
        if (openingConfirmed && (clause > start ? current[clause - 1] is ',' or '，' : introduction)
            && HasNewFullStop(current, limit)) return limit;
        if (clause > start) return clause;
        // v264：按词数硬切可能把关系从句的主语留在上段、系词挤到下段。在原本能发短译的
        // 同一帧退到从句之前，不降低稳定阈值，不改变终稿补译或另加等待。
        if (head > start && head < fallback) return head;
        int rangeCut = RangeBoundary(current, start, fallback, range, growingAt, out movedFrom);
        if (rangeCut != fallback) return rangeCut;
        if (!KeepNounGroup(current, start, cuts.Earlier, fallback)) return fallback;
        movedFrom = fallback;
        return cuts.Earlier;
    }

    // 仅从已经扫描过的完整词界中选取前一个切点，不倒扫字符串拆开连字符词。
    // 普通兜底仍可用最新词界，回退时才跳过 near 等介词和过短的前段。
    private readonly record struct WordCuts(int Complete, int Head, int Earlier)
    {
        internal int BeforePredicate(string text)
        {
            var last = LastWord(text.AsSpan(Earlier, Head - Earlier));
            return PredicateStarts.GetAlternateLookup<ReadOnlySpan<char>>().Contains(last) ? Earlier : Head;
        }

        internal WordCuts Advance(ReadOnlySpan<char> word, int count, int end)
        {
            bool usable = count >= MinHeadWords && word is not ("near" or "beside" or "above" or "below");
            return new(end, usable ? end : Head, Head);
        }
    }

    private static bool StartsPhrase(ReadOnlySpan<char> word, ReadOnlySpan<char> following)
    {
        var possessives = Possessives.GetAlternateLookup<ReadOnlySpan<char>>();
        return possessives.Contains(word)
            || word.Equals("about", StringComparison.OrdinalIgnoreCase) && possessives.Contains(following)
            || word.Equals("all", StringComparison.OrdinalIgnoreCase) && IsArticle(following);
    }

    // 仅放行两帧都已有的句尾。限定词组只差一个末词时，句号后的首字母
    // 仍可能小写，需要看到至少两个后续词。普通开场仍要求大写。
    private static bool CanFinishOpening(string text, int start, int limit, int words, int wordStart,
        int fallback, int earlier)
    {
        if (fallback == start) return IsOpeningBoundary(text, start, limit, words, wordStart);
        var tail = text.AsSpan(fallback, limit - fallback);
        if (tail.IsEmpty || !char.IsWhiteSpace(tail[0])) return false;
        if (text[limit] != '.')
            return IsFrequencyEnding(text.AsSpan(start, fallback - start), tail, text.AsSpan(limit));
        if (NextWord(tail).Length != tail.TrimStart().Length) return false;
        return IsOpeningBoundary(text, start, limit, words, wordStart, KeepNounGroup(text, start, earlier, fallback));
    }

    private static bool IsFrequencyEnding(ReadOnlySpan<char> prefix, ReadOnlySpan<char> tail, ReadOnlySpan<char> rest)
    {
        // 英文一般疑问句的时间状语已经稳定，下一帧又有完整的连接词。
        // 只取稳定状语，不抢译后续词，也不把复合词和普通名词短语当作状语。
        if (!char.IsWhiteSpace(rest[0]) || !PredicateStarts.GetAlternateLookup<ReadOnlySpan<char>>().Contains(NextWord(prefix)))
            return false;
        // 不能共用兜底禁切词表，其中的 a、an 也可能只是下一个名词的开头。
        if (rest.Trim() is not ("to" or "without" or "with" or "for" or "from")) return false;
        Span<Range> words = stackalloc Range[4];
        return tail.SplitAny(words, ReadOnlySpan<char>.Empty, StringSplitOptions.RemoveEmptyEntries) == 3
            && tail[words[0]] is "all" && tail[words[1]] is "the"
            && tail[words[2]] is "time" or "day" or "week" or "month" or "year";
    }

    // 兜底词数刚好落在限定词后的修饰语上。只回退到本帧已有的完整切点，
    // 让紧跟的单个尾词或 my Italian cookbook 一类词组一起译，不抢译尚未稳定的词。
    private static bool KeepNounGroup(string text, int start, int earlier, int end)
    {
        if (earlier <= start || earlier >= end) return false;
        var group = text.AsSpan(earlier, end - earlier);
        Span<Range> words = stackalloc Range[MinHeadWords];
        int count = group.SplitAny(words, ReadOnlySpan<char>.Empty, StringSplitOptions.RemoveEmptyEntries);
        if (count is < 2 or > 3) return false;
        var determiner = group[words[count - 2]];
        var modifier = group[words[count - 1]];
        if (modifier.Length < 2 || NextWord(modifier).Length != modifier.Length) return false;
        // 仅保护介词或并列词后的约数，turn around、look around 等动词搭配按原边界发送。
        var tail = text.AsSpan(end).TrimStart();
        var next = NextWord(tail);
        if (modifier.Equals("around", StringComparison.OrdinalIgnoreCase))
            return determiner is "with" or "for" or "at" or "of" or "by" or "from" or "or"
                && next is "a" or "an" && NextWord(tail[next.Length..]).Length > 1;
        bool possessive = Possessives.GetAlternateLookup<ReadOnlySpan<char>>().Contains(determiner);
        if (!possessive && !IsArticle(determiner)) return false;
        // 并列名词后接 in our … 等修饰语，保留第二个主语。不能拆开 between / both 等已有配对。
        if (count == 3 && group[words[0]].Equals("and", StringComparison.OrdinalIgnoreCase)
            && IsArticle(determiner) && StartsPossessiveModifier(tail)
            && IsIndependentHead(text.AsSpan(start, earlier - start))) return true;
        if (next.Length < 2 || next.Length == tail.Length || !char.IsAsciiLetterLower(next[0])
            || Connectors.GetAlternateLookup<ReadOnlySpan<char>>().Contains(next)
            || PredicateStarts.GetAlternateLookup<ReadOnlySpan<char>>().Contains(next)
            || LeadsIntoClause(text.AsSpan(end))) return false;
        char after = tail[next.Length];
        return after is ',' or '.' or '?' or '!'
            || possessive && char.IsAsciiLetterUpper(modifier[0]) && char.IsWhiteSpace(after);
    }

    private static bool StartsPossessiveModifier(ReadOnlySpan<char> tail)
    {
        var preposition = NextWord(tail);
        if (!preposition.Equals("in", StringComparison.OrdinalIgnoreCase)) return false;
        var rest = tail[preposition.Length..].TrimStart();
        var owner = NextWord(rest);
        return Possessives.GetAlternateLookup<ReadOnlySpan<char>>().Contains(owner)
            && NextWord(rest[owner.Length..]).Length >= 2;
    }

    private static bool IsOpeningBoundary(string current, int start, int limit, int words, int lastWord,
        bool completeGroup = false)
    {
        var prefix = current.AsSpan(start, limit - start);
        var next = current.AsSpan(limit);
        var last = current.AsSpan(lastWord, limit - lastWord);
        if (words < 3 || Connectors.GetAlternateLookup<ReadOnlySpan<char>>().Contains(last)) return false;
        // 标题末尾可以是编号。冒号后必须另起大写英文词，避免切开时间或比例。
        if (next[0] == ':') return char.IsAsciiLetterOrDigit(prefix[^1]) && StartsNewOpening(next);
        if (!char.IsAsciiLetter(prefix[^1])) return false;
        // 首字母大写的称谓、机构缩写以及识别器小写返回的军衔都等句点稳定。
        if (next[0] == '.') return char.IsAsciiLetterLower(last[0])
            && !last.Equals("capt", StringComparison.OrdinalIgnoreCase)
            && !last.Equals("lieut", StringComparison.OrdinalIgnoreCase)
            && HasNewFullStop(current, limit) && StartsNewOpening(next, completeGroup);
        var clauses = ClauseOpeners.GetAlternateLookup<ReadOnlySpan<char>>();
        // 引导从句结束后出现明确的主句。普通名词后的逗号仍可能只是插入语。
        if (next[0] == ',')
            return next.Length > 2 && char.IsWhiteSpace(next[1]) && clauses.Contains(NextWord(prefix))
                && !NextWord(next[1..]).IsEmpty;
        return words >= MinHeadWords && LeadsIntoClause(next);
    }

    internal static bool LeadsIntoClause(ReadOnlySpan<char> tail)
    {
        if (tail.IsEmpty || !char.IsWhiteSpace(tail[0])) return false;
        var word = NextWord(tail);
        return ClauseOpeners.GetAlternateLookup<ReadOnlySpan<char>>().Contains(word)
            || word.Equals("without", StringComparison.OrdinalIgnoreCase);
    }

    // 识别器偶尔把 without 粘在前一词上、漏掉首字母。只放行这一类完整修正，
    // 不能把 somewhere 误拆成 some where 时的 some 视为稳定词尾。
    private static bool IsRepairedClauseJoin(ReadOnlySpan<char> head, ReadOnlySpan<char> previous,
        ReadOnlySpan<char> current)
    {
        if (previous.IsEmpty || !char.IsAsciiLetterLower(previous[0])
            || current.IsEmpty || !char.IsWhiteSpace(current[0])) return false;
        var prior = NextWord(previous);
        var rest = current.TrimStart();
        var opener = NextWord(rest);
        return opener.SequenceEqual("without") && (prior.SequenceEqual(opener) || prior.SequenceEqual(opener[1..]))
            && NextWord(previous[prior.Length..]).Length >= 2 && NextWord(rest[opener.Length..]).Length >= 2
            && IsIndependentHead(head);
    }

    // 沿用已选好的完整词组切点。两帧还须同意其右侧的并列结构或句首后的介词短语。
    internal static bool IsStablePhraseBreak(ReadOnlySpan<char> head, ReadOnlySpan<char> previous,
        ReadOnlySpan<char> current, bool afterSentence)
    {
        if (current.IsEmpty || !char.IsWhiteSpace(current[0])) return false;
        var rest = current.TrimStart();
        var link = NextWord(rest);
        var modifier = afterSentence && (link.Equals("in", StringComparison.OrdinalIgnoreCase)
            || link.Equals("on", StringComparison.OrdinalIgnoreCase) || link.Equals("at", StringComparison.OrdinalIgnoreCase));
        if (!modifier && !link.Equals("and", StringComparison.OrdinalIgnoreCase)
            && !link.Equals("or", StringComparison.OrdinalIgnoreCase)) return false;
        rest = rest[link.Length..].TrimStart();
        var qualifier = NextWord(rest);
        if (modifier ? !Possessives.GetAlternateLookup<ReadOnlySpan<char>>().Contains(qualifier) : !IsArticle(qualifier))
            return false;
        rest = rest[qualifier.Length..].TrimStart();
        var word = NextWord(rest);
        if (word.Length < 2 || word.Length < rest.Length && !char.IsWhiteSpace(rest[word.Length])) return false;
        int offset = current.Length - rest.Length;
        // 已确认的句末之后，两帧都出现 in our 等完整搭配，当前帧已有后续词即可。
        if (modifier && previous.TrimEnd().SequenceEqual(current[..offset].TrimEnd()))
            return IsIndependentHead(head, requireArticle: true);
        if (!previous.StartsWith(current[..offset], StringComparison.Ordinal)) return false;
        var prior = NextWord(previous[offset..]);
        // 只允许识别帧最末的词继续增字。已有空格或标点的 car 改成 carpet 是改词。
        if (prior.Length < 2 || !word.StartsWith(prior, StringComparison.Ordinal)
            || previous.Length > offset + prior.Length && prior.Length != word.Length) return false;
        return IsIndependentHead(head, requireArticle: modifier);
    }

    private static bool IsIndependentHead(ReadOnlySpan<char> head, bool requireArticle = false)
    {
        // 左侧的孤立字母可能是待改写的残词，不能把它当作完整的词组末尾。
        if (head.Length < 2 || !char.IsAsciiLetter(head[^1]) || !char.IsAsciiLetter(head[^2])) return false;
        // between … and … 等配对结构要保留两侧语境，不为提早出字拆开。
        var pairs = PairedOpeners.GetAlternateLookup<ReadOnlySpan<char>>();
        int words = 0;
        bool precedingArticle = false;
        head = head.TrimStart();
        while (!head.IsEmpty)
        {
            var word = NextWord(head);
            if (word.IsEmpty || pairs.Contains(word)) return false;
            head = head[word.Length..];
            if (!head.IsEmpty && !char.IsWhiteSpace(head[0])) return false;
            head = head.TrimStart();
            // 介词可能属于上一个动词（count on、check in）。仅加速以“冠词 + 词”收尾的左段。
            if (requireArticle && head.IsEmpty && !precedingArticle) return false;
            precedingArticle = requireArticle && IsArticle(word);
            words++;
        }
        return words >= PhraseWords;
    }

    private static bool StartsNewOpening(ReadOnlySpan<char> next, bool completeGroup = false)
    {
        if (next.Length < 3 || !char.IsWhiteSpace(next[1])) return false;
        var tail = next[1..].TrimStart();
        var word = NextWord(tail);
        if (word.IsEmpty || !char.IsAsciiLetterUpper(word[0]) && !(completeGroup && word.Length >= 2)) return false;
        if (next[0] == ':') return word.Length > 1;
        // 仅补出句点和一个词时，识别器仍常在下一帧拆开前一串粘连词。
        var rest = tail[word.Length..];
        return !rest.IsEmpty && char.IsWhiteSpace(rest[0]) && !NextWord(rest).IsEmpty;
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

    internal static int InterruptedOpening(string text)
    {
        // 旧片已经译到逗号，残留的冠词和连词却被识别器并入下一片。只整理送译副本。
        // 沿用电影字幕确认的起点，还须有完整的英文后续词，避免把 A B 等字母选项当作新开头。
        int next = StandardSpeechBoundary.InterruptedOpening(text);
        return next > 0 && HasOpeningWords(text.AsSpan(next)) ? next : 0;
    }

    internal static string TranslationInput(string text)
    {
        if (!text.EndsWith('?')) return text;
        int stop = QuestionInterruption(text);
        if (stop < 0) return text;
        var tail = text.AsSpan(stop + 1).TrimStart();
        return string.Concat(text.AsSpan(0, stop), " ", char.ToLowerInvariant(tail[0]).ToString(), tail[1..]);
    }

    private static bool HasOpeningWords(ReadOnlySpan<char> opening)
    {
        var afterArticle = opening[NextWord(opening).Length..].TrimStart();
        var word = NextWord(afterArticle);
        return word.Length >= 2 && word.Length < afterArticle.Length && char.IsWhiteSpace(afterArticle[word.Length])
            && NextWord(afterArticle[word.Length..]).Length >= 2;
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

    private static ReadOnlySpan<char> LastWord(ReadOnlySpan<char> prefix)
    {
        int start = prefix.Length;
        while (start > 0 && !char.IsWhiteSpace(prefix[start - 1])) start--;
        return prefix[start..];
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
