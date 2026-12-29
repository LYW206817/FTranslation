using System.Windows.Threading;
using FastTranslation.Core.Speech;

namespace FastTranslation.App.Speech;

public sealed partial class SpeechWindow
{
    private readonly LiveCaptionReading _liveReading = new();
    private readonly DispatcherTimer _readingTimer = new(DispatcherPriority.Background);

    private SpeechLineRow LiveDisplay(SpeechLineRow display, SpeechLineRow? previous)
    {
        if (!_running || display.SentenceId < _sentenceIdOffset)
        {
            ResetLiveReading();
            return display;
        }

        var line = display.Line;
        var prior = previous?.SentenceId == display.SentenceId && !string.IsNullOrWhiteSpace(previous.MovieSourceText)
            ? previous : null;
        var draft = prior is not null && string.IsNullOrWhiteSpace(prior.MovieTargetText) ? prior.Line : null;
        // 等待下一片时，MovieText 可能仅返回旧尾片，保留已经合读的一对。
        if (draft is null && !line.IsPartialGapDraft && string.IsNullOrWhiteSpace(line.CurrentTarget) &&
            string.IsNullOrWhiteSpace(line.MovieText(line.Cue).Primary))
        {
            if (previous?.SentenceId == line.SentenceId && previous.Line.Target == line.Target &&
                previous.MovieTargetText.EndsWith(display.MovieTargetText, StringComparison.Ordinal) &&
                previous.MovieSourceText.EndsWith(display.MovieSourceText, StringComparison.Ordinal))
                return previous;
            return display;
        }

        var targetVisible = previous?.SentenceId == line.SentenceId && previous.Line.Cue.Target == line.Cue.Target &&
            !string.IsNullOrWhiteSpace(previous.MovieTargetText);
        var (text, waitMs) = _liveReading.Present(line, display.Cut, Environment.TickCount64, targetVisible, draft);
        _readingTimer.Stop();
        if (waitMs > 0)
        {
            // 只限 32 ms 的跨分行收尾校验，原文始终先显示。
            _readingTimer.Interval = TimeSpan.FromMilliseconds(waitMs);
            _readingTimer.Start();
        }
        return text == display.Movie ? display : display with { Movie = text };
    }

    private void ReadingTimer_Tick(object? sender, EventArgs e)
    {
        _readingTimer.Stop();
        if (_running && IsMovie && SelectedCaption() is null) RefreshView();
    }

    private void ResetLiveReading()
    {
        _readingTimer.Stop();
        _liveReading.Reset();
    }
}
