namespace FastTranslation.Core.Speech;

public sealed partial record SpeechTranscriptLine
{
    /// <summary>间隔后首片只有单侧文本。先显示已有正文，不借用前段译文，也不按等待时间清空。</summary>
    public bool IsPartialGapDraft => IsAfterGap && Cue == default && !IsFinal &&
        (string.IsNullOrWhiteSpace(Source) || string.IsNullOrWhiteSpace(Target));

    internal bool HasConfirmedEnding { get; init; }

    // 终稿不引入新的推断。只有两侧均沿用已经对齐的草稿时才维持它的放映位置。
    internal bool CanKeepEnding(string source, string target) =>
        IsAfterGap && Boundaries.Length != 0 && source.StartsWith(Source, StringComparison.Ordinal) &&
        target.StartsWith(Target, StringComparison.Ordinal) && LateEnding(Boundaries[0]).Length > 0;

    /// <summary>首片译文有时在下一片开头才补完。只调整展示位置，清空和修订仍按网关原始起点。</summary>
    internal string MovieTargetAt(CaptionStart start, CaptionStart cut, int? end = null)
    {
        var skip = cut == default && IsAfterGap && Boundaries.Length > 0 && start == Boundaries[0]
            ? LateEnding(start).Length : 0;
        return Target[(start.Target + skip)..(end ?? Target.Length)];
    }

    internal bool HasPendingEnding => !IsFinal && IsAfterGap && Boundaries.Length == 1 &&
        Cue == Boundaries[0] && LateEnding(Cue).Pending;

    private string HistoryTarget(CaptionStart from, CaptionStart to)
    {
        var text = Target[from.Target..to.Target];
        if (!IsAfterGap || Boundaries.Length == 0 || from != default) return text;
        var first = Boundaries[0];
        var move = LateEnding(first).Length;
        if (move == 0 || to.Target <= first.Target + move) return text;
        // 只在同一双语块内移动换行，不跨过语种切换或用户清空的位置。
        var newline = first.Target - 1;
        return text.Remove(newline, 1).Insert(newline + move, "\n");
    }

    private (int Length, bool Pending) LateEnding(CaptionStart start)
    {
        // 限英译中。前一组两侧都是未完的进行式，新原文已连续说了几个词且未断句，
        // 中文却在两三个汉字后就收句，随后另有正文。短答、数字及正常句末不猜接。
        if (IsFinal && !HasConfirmedEnding || LiveLanguage != "zh" || start.Source < 2 || start.Target < 2 ||
            Source[start.Source - 1] != '\n' || Target[start.Target - 1] != '\n' ||
            !Source.AsSpan(0, start.Source - 1).TrimEnd().EndsWith("ing", StringComparison.OrdinalIgnoreCase) ||
            !Target.AsSpan(0, start.Target - 1).TrimEnd().EndsWith("着", StringComparison.Ordinal)) return default;

        // 只看紧接分行的一个推理片，后片先出原文时也不能把已分开的短收尾带回来。
        var to = Boundaries.Length > 1 ? Boundaries[1] : new CaptionStart(Source.Length, Target.Length);
        var suffix = Target.AsSpan(start.Target, to.Target - start.Target);
        var end = suffix[..Math.Min(4, suffix.Length)].IndexOf('。');
        var length = end < 0 ? suffix.Length : end;
        if (length is < 1 or > 3 || length == 1 && end >= 0) return default;
        foreach (var c in suffix[..length])
            if (c is < '\u3400' or > '\u9fff') return default;
        if (!HasContinuousWords(Source.AsSpan(start.Source, to.Source - start.Source))) return default;
        if (end < 0 || suffix.Length == end + 1) return (0, true);
        return char.IsLetter(suffix[end + 1]) ? (end + 1, false) : default;
    }

    private static bool HasContinuousWords(ReadOnlySpan<char> source)
    {
        // 新原文本身已有两句话时，短句可能是独立回答，不移动译文。
        var stop = source.IndexOfAny(".!?。！？".AsSpan());
        if (stop >= 0 && !source[(stop + 1)..].IsWhiteSpace()) return false;
        var words = 0;
        var inWord = false;
        foreach (var c in source)
        {
            if (!char.IsAsciiLetter(c) && !char.IsWhiteSpace(c)) break;
            if (!inWord && char.IsAsciiLetter(c)) words++;
            inWord = char.IsAsciiLetter(c);
        }
        return words >= 5 || words == 4 && stop < 0;
    }
}
