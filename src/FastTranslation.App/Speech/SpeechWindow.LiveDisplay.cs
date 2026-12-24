using System.Windows.Threading;
using FastTranslation.Core.Speech;

namespace FastTranslation.App.Speech;

public sealed partial class SpeechWindow
{
    private readonly LiveCaptionReading _liveReading = new();
    private readonly DispatcherTimer _readingTimer = new(DispatcherPriority.Background);

    private SpeechLineRow? LiveDisplay(SpeechLineRow? display, SpeechLineRow? previous)
    {
        if (_paused) return previous ?? display;
        if (!_running || display is null || display.SentenceId < _sentenceIdOffset ||
            string.IsNullOrWhiteSpace(display.MovieSourceText) || string.IsNullOrWhiteSpace(display.MovieTargetText))
        {
            ResetLiveReading();
            return display;
        }

        // 等待同一发言的下一片时，MovieText 可能仅返回旧尾片，保留已合读的一对。
        var line = display.Line;
        if (string.IsNullOrWhiteSpace(line.CurrentTarget))
        {
            if (previous?.SentenceId == line.SentenceId && previous.Line.Target == line.Target &&
                previous.MovieTargetText.EndsWith(display.MovieTargetText, StringComparison.Ordinal) &&
                previous.MovieSourceText.EndsWith(display.MovieSourceText, StringComparison.Ordinal))
                return previous;
            return display;
        }

        var (text, waitMs) = _liveReading.Present(line, display.Cut, Environment.TickCount64);
        if (waitMs > 0 && previous is not null)
        {
            if (!_readingTimer.IsEnabled)
            {
                _readingTimer.Interval = TimeSpan.FromMilliseconds(waitMs);
                _readingTimer.Start();
            }
            return previous;
        }
        _readingTimer.Stop();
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
