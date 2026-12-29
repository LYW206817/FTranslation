namespace FastTranslation.Core.Speech;

/// <summary>实时字幕的阅读窗口。只保留当前片和一个相邻前缀，不缓存待播队列。</summary>
public sealed class LiveCaptionReading
{
    private const int MaxJoinLength = 24;
    private const int ContinuationMs = 1400;
    private const int EndingCheckMs = 32;
    private SpeechTranscriptLine? _shown;
    private SpeechTranscriptLine? _prefix;
    private long _since;
    private long _lastChange;
    private bool _canWaitForEnding;

    public void Reset()
    {
        _shown = _prefix = null;
        _canWaitForEnding = false;
    }

    /// <summary>旧句已稳定两秒且收到下一片原文时，可直接交接。计时本身不能清屏。</summary>
    public bool CanYieldToDraft(SpeechTranscriptLine displayed, long now) =>
        _shown is { } old && now - _lastChange >= 2000 &&
        old.SentenceId == displayed.SentenceId &&
        old.Target.AsSpan().TrimEnd().SequenceEqual(displayed.Target.AsSpan().TrimEnd()) &&
        !string.IsNullOrWhiteSpace(old.CurrentSource) && !string.IsNullOrWhiteSpace(old.CurrentTarget);

    /// <summary>接收双语片或间隔后的首个单侧草稿。若需稍后接替，返回等待毫秒数，由视图重新读取最新快照。</summary>
    /// <param name="targetAlreadyVisible">译文先于原文单独显示过时，补齐原文不能把译文退回等待态。</param>
    /// <param name="visibleDraft">浮窗上一帧只显示原文的草稿。补译与下一片同帧到达时，用它核对相邻片。</param>
    public (CaptionText Text, int WaitMs) Present(
        SpeechTranscriptLine line, CaptionStart cut, long now, bool targetAlreadyVisible = false,
        SpeechTranscriptLine? visibleDraft = null)
    {
        var completed = visibleDraft is null ? null : CompleteDraft(visibleDraft, line, cut);
        if (visibleDraft is not null && !line.IsPartialGapDraft && string.IsNullOrWhiteSpace(line.CurrentTarget))
        {
            // 下一片只有原文时，原有显示规则先放上一对。记录实际放出的这一片，译文到时仍能正常合读。
            if (completed is null) return (line.MovieText(cut), 0);
            line = completed;
            completed = null;
        }
        var old = _shown;
        var samePiece = old?.SentenceId == line.SentenceId && old.Cue == line.Cue;
        if (!samePiece)
        {
            // 正文到达即推进。阅读时长只决定能否带上半句，不阻塞新片。
            _prefix = completed ?? (old is not null && MayKeep(old, line, cut, now) ? old : null);
            _since = now;
            _canWaitForEnding = true;
        }
        if (old is null || !samePiece || old.Source != line.Source || old.Target != line.Target) _lastChange = now;
        _shown = line;
        if (line.IsPartialGapDraft) return (line.MovieText(cut), 0);
        if (_prefix is not null && !CanJoin(_prefix, line, cut)) _prefix = null;
        // 只合并首帧的疑似跨片收尾。原文补足后才命中条件时，不收回已显示的译文。
        var age = now - _since;
        if (_canWaitForEnding && !targetAlreadyVisible && age < EndingCheckMs && cut == default && line.HasPendingEnding)
            return (new(line.CurrentSource, ""), EndingCheckMs - (int)age);
        _canWaitForEnding = false;
        return (Display(line, cut), 0);
    }

    private bool MayKeep(SpeechTranscriptLine old, SpeechTranscriptLine line, CaptionStart cut, long now)
    {
        var length = (old.IsSingleLanguage ? old.CurrentSource : old.CurrentTarget).Trim().Length;
        if (length is 0 or > MaxJoinLength) return false;
        if (line.SentenceId == old.SentenceId)
            return now - _since < Math.Clamp(800 + 45 * length, 1000, 1500) ||
                now - _lastChange < ContinuationMs && IsUnfinished(old);

        // VAD 有时将同一句话切成两个发言。只合读紧邻、未完、同一显示方式的片段。
        return old.IsFinal && old.SentenceId + 1 == line.SentenceId && !old.IsAfterGap && !line.IsAfterGap &&
            line.Cue == default && cut == default && now - _lastChange < ContinuationMs && IsUnfinished(old);
    }

    private static bool IsUnfinished(SpeechTranscriptLine old)
    {
        var source = old.CurrentSource.AsSpan().Trim();
        if (source.IsEmpty || source[^1] is '.' or '!' or '?' or '。' or '！' or '？' or '…') return false;
        if (old.IsSingleLanguage) return source[^1] is >= '\u3400' and <= '\u9fff' or ',' or '，' or '、';
        var target = old.CurrentTarget.AsSpan().Trim();
        // 原文可能不带标点。双语跨发言仍须译文明确以续句标点结束。
        return !target.IsEmpty && target[^1] is ',' or '，' or '、';
    }

    private CaptionText Display(SpeechTranscriptLine line, CaptionStart cut)
    {
        if (_prefix is null) return line.MovieText(cut);
        if (_prefix.SentenceId != line.SentenceId)
        {
            var previous = _prefix.MovieText(_prefix.Cue);
            var current = line.MovieText(cut);
            return new(Join(previous.Secondary, current.Secondary), Join(previous.Primary, current.Primary));
        }
        var start = _prefix.Cue;
        var source = line.Source[start.Source..];
        return line.IsSingleLanguage ? new("", source) : new(source, line.MovieTargetAt(start, cut));
    }

    private static string Join(string left, string right)
    {
        if (left.Length == 0 || right.Length == 0) return left + right;
        var space = !char.IsWhiteSpace(left[^1]) && char.IsAsciiLetterOrDigit(right[0]) &&
            (char.IsAsciiLetterOrDigit(left[^1]) || left[^1] == ',');
        return space ? left + " " + right : left + right;
    }

    // 同一批增量只投递最新快照。上一片的译文可能从未绘制过，只从确认连续的双语边界补出这一片。
    private static SpeechTranscriptLine? CompleteDraft(SpeechTranscriptLine draft, SpeechTranscriptLine line, CaptionStart cut)
    {
        if (draft.SentenceId != line.SentenceId || draft.IsFinal || (draft.IsAfterGap || line.IsAfterGap) && draft.Cue == default ||
            draft.IsStandard || line.IsStandard || line.Boundaries.Length == 0 ||
            draft.Cue != (line.Boundaries.Length > 1 ? line.Boundaries[^2] : default) ||
            draft.Cue.Source < cut.Source || draft.Cue.Target < cut.Target ||
            string.IsNullOrWhiteSpace(draft.CurrentSource) || !string.IsNullOrWhiteSpace(draft.CurrentTarget) ||
            line.Cue.Target <= draft.Cue.Target) return null;

        var source = line.Source.AsSpan(0, line.Cue.Source);
        var target = line.Target.AsSpan(0, line.Cue.Target);
        if (!source.StartsWith(draft.Source, StringComparison.Ordinal) || !target.StartsWith(draft.Target, StringComparison.Ordinal) ||
            source[draft.Cue.Source..].ContainsAny('\r', '\n') || target[draft.Cue.Target..].ContainsAny('\r', '\n') ||
            target[draft.Cue.Target..].Trim().Length is 0 or > MaxJoinLength) return null;

        var completed = draft with { Source = source.ToString(), Target = target.ToString() };
        return string.IsNullOrWhiteSpace(completed.MovieText(draft.Cue).Secondary) ? null : completed;
    }

    private static bool CanJoin(SpeechTranscriptLine old, SpeechTranscriptLine line, CaptionStart cut)
    {
        if (line.IsSingleLanguage != old.IsSingleLanguage) return false;
        if (old.SentenceId != line.SentenceId)
            return cut == default && line.Cue == default && !line.IsAfterGap &&
                line.CurrentSource.Length <= 72 && line.CurrentTarget.Length <= 48 &&
                !string.IsNullOrWhiteSpace(line.CurrentSource) &&
                (line.IsSingleLanguage
                    ? line.CurrentSource.AsSpan().TrimStart()[0] is >= '\u3400' and <= '\u9fff'
                    : !string.IsNullOrWhiteSpace(line.CurrentTarget));

        // 同一发言内必须连续追加，改词、换行、清空或跳片时不能沿用原来的偏移。
        return old.Cue.Source >= cut.Source && old.Cue.Target >= cut.Target &&
            old.Source.Length == line.Cue.Source && old.Target.Length == line.Cue.Target &&
            line.Source.StartsWith(old.Source, StringComparison.Ordinal) &&
            line.Target.StartsWith(old.Target, StringComparison.Ordinal);
    }
}
