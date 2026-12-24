using System.Windows.Threading;

namespace FastTranslation.App.Speech;

public sealed partial class SpeechWindow
{
    private static readonly TimeSpan SentenceHold = TimeSpan.FromMilliseconds(1500);
    private readonly DispatcherTimer _holdTimer = new(DispatcherPriority.Background);
    private (int Id, string Target)? _heldPair;
    private bool _holdExpired;

    // 切视频时系统回环没有换片事件。只在已收到明确的新原文后计时，避免静音时误清字幕。
    private SpeechLineRow? LimitCaptionHold(SpeechLineRow? latest, SpeechLineRow? display, SpeechLineRow? previous)
    {
        if (latest is null || latest.IsFinal || latest.Line.IsHistoryOnly ||
            !string.IsNullOrWhiteSpace(latest.Line.CurrentTarget))
        {
            ResetCaptionHold();
            return display;
        }

        // MovieText() 可能回退到同一发言的上一对。只看切点后的新原文，保留单语合并规则。
        var draft = latest.Line.MovieText(latest.Line.Cue);
        if (!string.IsNullOrWhiteSpace(draft.Primary))
        {
            ResetCaptionHold();
            return display;
        }
        if (!_running)
        {
            ResetCaptionHold();
            return previous ?? display;
        }
        if (!draft.Secondary.Any(char.IsLetterOrDigit)) return previous ?? display;
        if (display is null || string.IsNullOrWhiteSpace(display.MovieTargetText))
        {
            ResetCaptionHold();
            return display;
        }

        TrackCaptionHold(display);
        // 亮出新原文后不再把旧译文挂回去。译文返回时仍走正常的配对、合读和翻页。
        return _holdExpired ? latest with { Movie = draft, NextSource = "" } : display;
    }

    private void TrackCaptionHold(SpeechLineRow display)
    {
        // 仅实时同传使用原有 1.5 秒接替。已译内容未变时，新原文增字不续时。
        var key = (display.SentenceId, display.Line.Target);
        if (_heldPair == key) return;
        ResetCaptionHold();
        _heldPair = key;
        _holdTimer.Interval = SentenceHold;
        _holdTimer.Start();
    }

    private void HoldTimer_Tick(object? sender, EventArgs e)
    {
        _holdTimer.Stop();
        _holdExpired = true;
        if (_running && IsMovie && SelectedCaption() is null) RefreshView();
    }

    private void ResetCaptionHold()
    {
        _holdTimer.Stop();
        _heldPair = null;
        _holdExpired = false;
    }
}
