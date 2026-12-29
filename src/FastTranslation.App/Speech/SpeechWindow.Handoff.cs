using System.Windows;
using System.Windows.Threading;
using FastTranslation.Core.Speech;

namespace FastTranslation.App.Speech;

public sealed partial class SpeechWindow
{
    private readonly DispatcherTimer _previewTimer = new(DispatcherPriority.Background)
    {
        Interval = TimeSpan.FromMilliseconds(180)
    };
    private (int Id, CaptionStart Cue)? _pendingPreview;
    private int _lastResumeHintId;
    private long _liveStreamStart;
    private long _newSpeechStart;

    internal void NotifyLiveResume(LiveResume? hint)
    {
        if (!_running || Mode != SpeechMode.Live) return;
        if (hint is not { } resume)
        {
            ResetResumeHints();
            ResetLiveReading();
            return;
        }
        if (resume.SentenceId <= _lastResumeHintId) return;
        _lastResumeHintId = resume.SentenceId;
        // 预告不是正文。等真实字幕接替，绝不按等待时间把当前画面清掉。
        _newSpeechStart = (long)resume.SentenceId + _sentenceIdOffset;
        if (!resume.StartsNewStream) return;
        _liveStreamStart = _newSpeechStart;
        ResetLivePreview();
        ResetLiveReading();
    }

    private void ResetResumeHints()
    {
        ResetLivePreview();
        _lastResumeHintId = 0;
        _liveStreamStart = _newSpeechStart = 0;
    }

    private SpeechLineRow? CurrentLiveCaption(SpeechLineRow? current, SpeechLineRow? previous)
    {
        if (current is null) return null;
        // 即使旧流补了新的终稿，也只保留换线时用户看到的那一帧，直到下一条有字。
        if (current.SentenceId < _liveStreamStart) return previous;
        if (_paused) return previous ?? current;
        if (previous?.SentenceId < Math.Max(_liveStreamStart, _sentenceIdOffset)) previous = null;
        var resumed = _newSpeechStart > 0 && current.SentenceId >= _newSpeechStart;
        var line = current.Line;
        var start = line.Cue.Source;
        var afterGap = line.IsAfterGap && (start == 0 || line.Source[start - 1] == '\n');
        var draft = line.MovieText(line.Cue);
        var pending = _running && !line.IsFinal && string.IsNullOrWhiteSpace(line.CurrentTarget) &&
            string.IsNullOrWhiteSpace(draft.Primary) && draft.Secondary.Any(char.IsLetterOrDigit);
        if (resumed)
        {
            _newSpeechStart = 0;
            ResetLiveReading();
        }

        var display = current;
        if (pending && !resumed && !afterGap && previous is not null)
        {
            var pair = current.MovieTargetVisibility == Visibility.Visible
                ? current : LiveDisplayWhileWaiting(current, previous);
            if (pair.MovieTargetVisibility == Visibility.Visible &&
                !_liveReading.CanYieldToDraft(pair.Line, Environment.TickCount64) &&
                !(previous.SentenceId == current.SentenceId && previous.MovieTargetVisibility != Visibility.Visible &&
                  previous.Line.Cue == line.Cue))
            {
                var shown = LiveDisplay(pair, previous);
                return PreviewWhileTranslating(shown, line, draft.Secondary);
            }
        }
        ResetLivePreview();
        if (pending) display = current with { Movie = draft };
        return LiveDisplay(display, previous);
    }

    private SpeechLineRow PreviewWhileTranslating(SpeechLineRow pair, SpeechTranscriptLine line, string source)
    {
        // 短暂的原译文先后到达不闪第三行。若译文确实落后，单独预览下一句原文。
        // 译文一到就上屏，不经过这个计时器，也不将旧译文配给新原文。
        var key = (line.SentenceId, line.Cue);
        if (_pendingPreview != key)
        {
            _previewTimer.Stop();
            _pendingPreview = key;
            _previewTimer.Start();
        }
        var text = _previewTimer.IsEnabled ? "" : source;
        return pair.NextSource == text ? pair : pair with { NextSource = text };
    }

    private void PreviewTimer_Tick(object? sender, EventArgs e)
    {
        _previewTimer.Stop();
        if (_running && IsMovie && SelectedCaption() is null) RefreshView();
    }

    private void ResetLivePreview()
    {
        _pendingPreview = null;
        _previewTimer.Stop();
    }
}
