namespace FastTranslation.Core.Speech;

/// <summary>实时字幕的阅读窗口。只保留当前片和一个相邻前缀，不缓存待播队列。</summary>
public sealed class LiveCaptionReading
{
    private const int MaxExtraMs = 650;
    private const int MaxJoinLength = 24;
    private const int MinHoldLength = 3;
    private SpeechTranscriptLine? _shown;
    private SpeechTranscriptLine? _prefix;
    private long _since;
    private (int Id, long Until)? _waiting;

    public void Reset()
    {
        _shown = _prefix = null;
        _waiting = null;
    }

    /// <summary>只传入已经配对的实时双语片。若需稍后接替，返回等待毫秒数，由视图重新读取最新快照。</summary>
    public (CaptionText Text, int WaitMs) Present(SpeechTranscriptLine line, CaptionStart cut, long now)
    {
        var old = _shown;
        var samePiece = old?.SentenceId == line.SentenceId && old.Cue == line.Cue;
        if (!samePiece)
        {
            var length = old?.CurrentTarget.Trim().Length ?? 0;
            var remaining = Math.Clamp(800 + 45 * length, 1000, 1500) - (now - _since);
            if (remaining > 0 && length >= MinHoldLength &&
                old is { IsFinal: true } && old.SentenceId != line.SentenceId)
            {
                // 新句的增量不续时。期间若再换一句，直接追上最新内容。
                _waiting ??= (line.SentenceId, now + Math.Min(remaining, MaxExtraMs));
                var wait = _waiting.Value;
                if (wait.Id == line.SentenceId && wait.Until > now)
                    return (Display(old), (int)(wait.Until - now));
            }
            // 合读上限只控制同屏字数，不能使超过上限的长译文反而更快消失。
            _prefix = remaining > 0 && length <= MaxJoinLength && old?.SentenceId == line.SentenceId ? old : null;
            _since = now;
        }

        _waiting = null;
        _shown = line;
        if (_prefix is not null && !CanJoin(_prefix, line, cut)) _prefix = null;
        return (Display(line), 0);
    }

    private CaptionText Display(SpeechTranscriptLine line)
    {
        var start = _prefix?.Cue ?? line.Cue;
        return new(line.Source[start.Source..], line.Target[start.Target..]);
    }

    // 两路必须都是同一发言中连续追加的内容。识别改词、清空或跳片时，不拼接猜测的旧前缀。
    private static bool CanJoin(SpeechTranscriptLine old, SpeechTranscriptLine line, CaptionStart cut) =>
        old.Cue.Source >= cut.Source && old.Cue.Target >= cut.Target &&
        old.Source.Length == line.Cue.Source && old.Target.Length == line.Cue.Target &&
        line.Source.StartsWith(old.Source, StringComparison.Ordinal) &&
        line.Target.StartsWith(old.Target, StringComparison.Ordinal);
}
