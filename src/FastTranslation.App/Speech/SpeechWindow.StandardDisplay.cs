using System.Windows.Threading;
using FastTranslation.Core.Speech;

namespace FastTranslation.App.Speech;

public sealed partial class SpeechWindow
{
    private static readonly TimeSpan StandardDraftGrace = TimeSpan.FromMilliseconds(1500);
    private readonly DispatcherTimer _draftTimer = new(DispatcherPriority.Background) { Interval = StandardDraftGrace };
    private (int SentenceId, int TargetEnd)? _waitingFor;
    private bool _draftDue;
    private SpeechLineRow? _presentedStandard;

    private SpeechLineRow? StandardDisplay(SpeechLineRow current, SpeechLineRow? previous)
    {
        var line = current.Line;
        if (line.IsFinal || line.Cue.Target < line.Target.Length)
        {
            ResetDraft();
            return IncludeUnseen(current);
        }

        // v266：MovieText 可能正在展示上一个完整片段。用当前切点单独取待译尾段，
        // 不能把已经到达的原文和上一片中文硬拼，也不能把新回来的中文藏在待译行后面。
        var draft = line.MovieText(line.Cue);
        if (!string.IsNullOrWhiteSpace(draft.Primary))
        {
            ResetDraft();
            return current;
        }

        if (!_running && previous is not null) return previous;
        var pending = IncludeUnseen(current);
        var hasPair = !string.IsNullOrWhiteSpace(pending.MovieTargetText);
        if (!draft.Secondary.Any(char.IsLetterOrDigit))
            return hasPair ? pending : previous;

        TrackDraft(line);
        if (_draftDue)
            return current.Movie == draft ? current : current with { Movie = draft };
        if (hasPair) return pending;

        // 下一句原文可能早于上一句的收尾译文。只在等待窗口内补上相邻的上一对，
        // 不能覆盖新句已有的译文，也不回放更早的历史。
        if (previous?.SentenceId == current.SentenceId && !string.IsNullOrWhiteSpace(previous.MovieTargetText))
            return previous;
        if (_lines.Count >= 2 && !string.IsNullOrWhiteSpace(_lines[^2].MovieTargetText))
            return IncludeUnseen(_lines[^2]);
        if (previous is not null && !string.IsNullOrWhiteSpace(previous.MovieTargetText)) return previous;
        return current;
    }

    private void TrackDraft(SpeechTranscriptLine line)
    {
        // 同一段每次增字都重置定时器会让旧字幕无限滞留。只以句号和累计译文终点换代。
        var key = (line.SentenceId, line.Target.Length);
        if (_waitingFor == key || !_running) return;
        ResetDraft();
        _waitingFor = key;
        _draftTimer.Start();
    }

    private void DraftTimer_Tick(object? sender, EventArgs e)
    {
        _draftTimer.Stop();
        if (!_running || !IsMovie || _waitingFor is null) return;
        _draftDue = true;
        RefreshView();
    }

    private void ResetDraft()
    {
        _draftTimer.Stop();
        _waitingFor = null;
        _draftDue = false;
    }

    private SpeechLineRow IncludeUnseen(SpeechLineRow row)
    {
        // v266：UI 会把同句的多帧合成最后一帧。终稿可能已指向后一片，导致全文完整、
        // 电影字幕却漏掉前一片。只合并本次排版前没显示过的连续双语片段，不排队重播。
        var line = row.Line;
        if (line.Cue.Target <= row.Cut.Target || row.IsUntranslated
            || row.MovieSourceText.Length == 0 || row.MovieTargetText.Length == 0) return row;
        var end = line.Cue.Target == line.Target.Length
            ? line.Cue : new CaptionStart(line.Source.Length, line.Target.Length);
        var start = row.Cut;
        if (_presentedStandard is { } painted && painted.SentenceId == row.SentenceId)
        {
            var old = painted.Line;
            var limit = old.Cue.Target == old.Target.Length
                ? old.Cue : new CaptionStart(old.Source.Length, old.Target.Length);
            if (limit.Target == end.Target)
            {
                // 相同的已译前缀可能不断收到新的尾词；保留合并后的范围，避免只剩最后半句。
                if (painted.MovieTargetText.Length <= row.MovieTargetText.Length || old.Target != line.Target)
                    return row;
                limit = new(limit.Source - painted.MovieSourceText.Length, limit.Target - painted.MovieTargetText.Length);
            }
            if (limit.Source < start.Source || limit.Target < start.Target
                || limit.Source >= end.Source || limit.Target >= end.Target
                || !line.Source.AsSpan().StartsWith(old.Source.AsSpan(0, limit.Source), StringComparison.Ordinal)
                || !line.Target.AsSpan().StartsWith(old.Target.AsSpan(0, limit.Target), StringComparison.Ordinal))
                return row;
            start = limit;
        }
        if (start.Target >= end.Target - row.MovieTargetText.Length) return row;
        return row with { Movie = new(line.Source[start.Source..end.Source], line.Target[start.Target..end.Target]) };
    }
}
