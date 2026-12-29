using System.Windows;
using FastTranslation.Core;
using FastTranslation.Core.Speech;

namespace FastTranslation.App.Speech;

public sealed partial class SpeechWindow
{
    internal const string LivePausedText = "已暂停";
    internal LiveSpeechMonitor? LiveMonitor { get; set; }
    internal LocalSpeechTrace? SpeechTrace { get; set; }
    private LiveSpeechStatus _lastStatus;
    private bool _awaitingFirstLiveCaption;

    private void UpdateLiveProgress()
    {
        if (!_running || Mode != SpeechMode.Live || LiveMonitor is null || _lastStatus == LiveMonitor.Status) return;
        // 音量、停顿和连接状态只更新状态文字。上一句在有新正文之前始终可读。
        UpdateEmptyHint(IsMovie ? MoviePanel.DataContext is null : _lines.Count == 0);
    }

    private void UpdateEmptyHint(bool empty)
    {
        if (!empty) _awaitingFirstLiveCaption = false;
        var live = Mode == SpeechMode.Live;
        var show = empty && (!live || !_running && !_paused || _awaitingFirstLiveCaption);
        EmptyHint.Text = show ? (_running ? "正在听取系统声音…" : StateText.Text) : "";
        EmptyHint.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (!_running || !live) return;

        _lastStatus = LiveMonitor?.Status ?? LiveSpeechStatus.Listening;
        var state = _lastStatus switch
        {
            LiveSpeechStatus.Reconnecting => "正在重连",
            LiveSpeechStatus.WaitingForBoth => "等待识别结果",
            LiveSpeechStatus.WaitingForSource => "等待原文",
            LiveSpeechStatus.Translating => "等待译文",
            LiveSpeechStatus.Recognizing when empty => "识别中",
            _ => empty && !_awaitingFirstLiveCaption ? "等待字幕" : "同传中"
        };
        // 窄窗优先显示有效状态，避免只看见截断的语言名称。
        StateText.Text = $"{state} · {LanguageCatalog.LiveTranslationTargets[LiveTargetLanguage]}";
    }

    private void PresentMovieCaption(SpeechLineRow? display)
    {
        var previous = MoviePanel.DataContext as SpeechLineRow;
        if (display == previous) return;
        var hadPreview = MovieNext.Visibility == Visibility.Visible;
        MoviePanel.DataContext = display;
        SpeechTrace?.Text(SpeechPoint.Display, display?.MovieSourceText, display?.MovieTargetText,
            display?.SentenceId, display?.Line.IsFinal,
            sourceChanged: previous?.MovieSourceText != display?.MovieSourceText,
            targetChanged: previous?.MovieTargetText != display?.MovieTargetText);
        if (Mode == SpeechMode.Live && hadPreview != HasLivePreview) FitContent();
        FollowLiveCaption();
    }

    private bool HasLivePreview => Mode == SpeechMode.Live && MoviePanel.DataContext is SpeechLineRow { NextSource.Length: > 0 };
}
