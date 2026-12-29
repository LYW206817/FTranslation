namespace FastTranslation.Core.Speech;

/// <summary>界面的一组字幕。单语时只填主行，不改动上游原文或译文。</summary>
public readonly record struct CaptionText(string Secondary, string Primary);

public sealed partial record SpeechTranscriptLine
{
    internal bool IsStandard { get; init; }
    internal string? LiveLanguage { get; init; }
    internal bool IsSingleLanguage => LiveLanguage is { } language && IsSameLanguage(CurrentSource, CurrentTarget, language);
    internal CaptionStart[] Boundaries { get; init; } = [];

    /// <summary>按已译原文判定句尾，排除同帧还在识别的尾词。</summary>
    public bool EndsStandardSentence => IsStandard && StandardSpeechBoundary.EndsSentence(
        Source.AsSpan(0, Cue.Target == Target.Length ? Cue.Source : Source.Length));

    /// <summary>当前的电影字幕；等待译文时可保留清空位置之后的上一对。</summary>
    public CaptionText MovieText(CaptionStart cut = default)
    {
        var source = CurrentSource;
        var target = MovieTargetAt(Cue, cut);
        if (LiveLanguage is not { } language) return Pair(source, target, false);
        // v266：识别器可能先把外语猜成一个汉字。仅暂缓没有对应译文的单字草稿，
        // 不过滤真实短答、全文或同传；同一帧带回的上一片译文仍由下方正常配对。
        if (IsStandard && !IsFinal && string.IsNullOrWhiteSpace(target) && IsLoneHan(source))
        {
            if (Cue.Target <= cut.Target) return new("", "");
        }
        else if (IsSameLanguage(source, target, language)) return Pair(source, target, true);
        if (HasUntranslatedTail || !string.IsNullOrWhiteSpace(target) || Cue.Target <= cut.Target || Cue.Source < cut.Source)
            return Pair(source, target, false);

        // v240：新片原文常比译文先到；这时平移两个起点会清空主行，且不能把旧译文配给新原文。
        // 从清空边界之后保留上一整对，等新译文有可见字符再一起切换；全文仍使用原始快照。
        var start = Boundaries.Length > 1 ? Boundaries[^2] : default;
        if (start.Source < cut.Source || start.Target < cut.Target) start = cut;
        var previousTarget = MovieTargetAt(start, cut, Cue.Target);
        if (string.IsNullOrWhiteSpace(previousTarget)) return Pair(source, target, false);
        var previousSource = Source[start.Source..Cue.Source];
        return Pair(previousSource, previousTarget, IsSameLanguage(previousSource, previousTarget, language));
    }

    /// <summary>全文只在单语、双语发生切换时分组，保留整段划选。cut 为清空后可见的首对起点。</summary>
    public IEnumerable<CaptionText> HistoryText(CaptionStart cut = default)
    {
        foreach (var (source, target, single) in HistoryPairs(cut, forDisplay: true))
            yield return Pair(source, target, single);
    }

    // 记录仍需能分别复制两路原文。只复用全文的分组与同语种判定，不把合并后的显示行当作原始数据。
    internal IEnumerable<(string Source, string Target, bool Single)> HistoryPairs(
        CaptionStart cut = default, bool forDisplay = false)
    {
        // v227：同一发言里能先说中文再说日语。只判断整句会把前半段显示两遍，或丢掉后半段的原文。
        var group = cut;
        var start = cut;
        bool? single = null;
        for (var i = 0; i <= Boundaries.Length; i++)
        {
            var end = i < Boundaries.Length ? Boundaries[i] : new CaptionStart(Source.Length, Target.Length);
            if (end.Source < start.Source || end.Target < start.Target || end == start) continue;

            var merge = LiveLanguage is not null
                && IsSameLanguage(Source[start.Source..end.Source], Target[start.Target..end.Target], LiveLanguage);
            // 尾段补译失败时把它单独留在“未翻译”提示前，不能把前面成功的译文配给它。
            if (single.HasValue && (single != merge || HasUntranslatedTail && start == Cue))
            {
                yield return Block(group, start, single.Value);
                group = start;
            }
            single = merge;
            start = end;
        }
        if (single.HasValue) yield return Block(group, start, single.Value);

        (string, string, bool) Block(CaptionStart from, CaptionStart to, bool merged) =>
            (Source[from.Source..to.Source], forDisplay ? HistoryTarget(from, to) : Target[from.Target..to.Target], merged);
    }

    internal static CaptionText Pair(string source, string target, bool merged)
    {
        // 模型可能把同语种译文改写为另一种说法。始终保留原话，避免迟来的译文替换正在读的字。
        if (merged) return new("", source);
        var hide = string.Equals(source.Trim(), target.Trim(), StringComparison.Ordinal);
        return new(hide ? "" : source, target);
    }

    private static bool IsSameLanguage(string source, string target, string language)
    {
        if (string.IsNullOrWhiteSpace(source)) return false;
        if (string.Equals(source.Trim(), target.Trim(), StringComparison.OrdinalIgnoreCase)) return true;

        // 3.8 不支持 same_language_skip_options。只认当前片的可靠证据，不能把夹在外语里的汉字当成中文整句。
        if (HasTargetScript(source, language)) return true;

        // 共享字母表的语种不能靠字形合并。短句或未覆盖的语种，只有两路文字本身相符才折叠。
        if (language is "en" or "es" or "fr" or "de" or "it" or "pt")
        {
            var detected = SourceLanguageDetector.Detect(source);
            if (detected.IsConfident && detected.Code == language) return true;
        }
        // 不能把小数点、范围符等当作句末标点去掉，两个不同数值仍需分别展示。
        if (string.IsNullOrWhiteSpace(target) || source.Any(char.IsDigit) || target.Any(char.IsDigit)) return false;
        static string Words(string text) => string.Concat(text.Where(c => !char.IsPunctuation(c) && !char.IsWhiteSpace(c)));
        var words = Words(source);
        return words.Any(char.IsLetter) && string.Equals(words, Words(target), StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasTargetScript(string source, string language)
    {
        if (language == "zh") return IsChineseCue(source);
        // 只列出在同传目录中有区分度的文字。日、韩允许夹用汉字，但单凭汉字不判为日、韩。
        var matched = false;
        foreach (var c in source)
        {
            if (!char.IsLetter(c)) continue;
            if (language is "ja" or "ko" && c is >= '\u3400' and <= '\u9fff') continue;
            matched = language switch
            {
                "ja" => c is >= '\u3040' and <= '\u30ff' or >= '\uff66' and <= '\uff9f',
                "ko" => c is >= '\uac00' and <= '\ud7af',
                "th" => c is >= '\u0e00' and <= '\u0e7f',
                "el" => c is >= '\u0370' and <= '\u03ff',
                "he" => c is >= '\u0590' and <= '\u05ff',
                "bn" => c is >= '\u0980' and <= '\u09ff',
                "pa" => c is >= '\u0a00' and <= '\u0a7f',
                "gu" => c is >= '\u0a80' and <= '\u0aff',
                "kn" => c is >= '\u0c80' and <= '\u0cff',
                "ml" => c is >= '\u0d00' and <= '\u0d7f',
                _ => false
            };
            if (!matched) return false;
        }
        return matched;
    }

    private static bool IsLoneHan(string source)
    {
        bool seen = false;
        foreach (var c in source)
        {
            if (char.IsWhiteSpace(c) || char.IsPunctuation(c)) continue;
            if (seen || c is < '\u3400' or > '\u9fff') return false;
            seen = true;
        }
        return seen;
    }

    private static bool IsChineseCue(string source)
    {
        // v227：切回中文时，一处游离的假名会把整段又拆成双行。至少四个汉字且有两种
        // 不同的简体中文常用字才采信中文；纯日文汉字词加一个助词不够。这里只判展示，不修写原话。
        const int MinHanWithKana = 4;
        const string ChineseMarkers = "这个们从还没吗让请给说对应该为并过总讲话语谁";
        int han = 0;
        char marker = default;
        bool distinct = false, kana = false;
        foreach (var c in source)
        {
            if (!char.IsLetter(c)) continue;
            if (!kana && c is >= '\u3041' and <= '\u3096')
            {
                kana = true;
                continue;
            }
            if (c is < '\u3400' or > '\u9fff') return false;
            han++;
            if (!ChineseMarkers.Contains(c)) continue;
            distinct |= marker != default && marker != c;
            marker = c;
        }
        return han > 0 && (!kana || han >= MinHanWithKana && distinct);
    }

    internal static CaptionStart[] TrackBoundaries(SpeechTranscriptLine? previous, string source, string target,
        CaptionStart cue, SpeechMode mode)
    {
        if (cue == default) return [];
        if (previous is null || previous.Cue == default) return [cue];

        // 正常追加仅在切片时分配；终稿改写时，不能把旧字符偏移硬套在新的句子上。
        var old = previous.Cue;
        if (cue == old
            && source.AsSpan().StartsWith(previous.Source.AsSpan(0, old.Source), StringComparison.Ordinal)
            && target.AsSpan().StartsWith(previous.Target.AsSpan(0, old.Target), StringComparison.Ordinal))
            return previous.Boundaries;
        // v265：标准短译快照在已译前缀后还带着待识别的尾词。尾词回改不应抹掉已译边界，
        // 否则电影字幕会从上一页重播。已有译文和对应原文仍须逐字匹配，同传仍核对完整快照。
        var confirmed = mode == SpeechMode.Standard && old.Target > 0 && old.Target == previous.Target.Length
            ? old.Source : previous.Source.Length;
        if (cue.Source > old.Source && cue.Target > old.Target
            && source.AsSpan().StartsWith(previous.Source.AsSpan(0, confirmed), StringComparison.Ordinal)
            && target.StartsWith(previous.Target, StringComparison.Ordinal))
            return [.. previous.Boundaries, cue];
        if (previous.Boundaries.Length < 2) return [cue];
        var kept = new List<CaptionStart>();
        foreach (var boundary in previous.Boundaries.AsSpan(..^1))
        {
            if (boundary.Relocate(previous, source, target) is not { } moved
                || moved.Source >= cue.Source || moved.Target >= cue.Target) continue;
            if (kept.Count == 0 || moved.Source > kept[^1].Source && moved.Target > kept[^1].Target)
                kept.Add(moved);
        }
        kept.Add(cue);
        return kept.ToArray();
    }
}
