using FastTranslation.App.Speech;
using FastTranslation.Core;
using FastTranslation.Core.Speech;

namespace FastTranslation.App;

public partial class App
{
    private SpeechWindow? _speechWindow;
    private SpeechWindow? _speechSizePreview;
    private bool _speechHiddenForCapture;

    private SpeechWindow GetOrCreateSpeechWindow()
    {
        _speechSizePreview?.Close();
        if (_speechWindow is { } existing) return existing;

        var window = new SpeechWindow();
        window.SetAppearance(_settings);
        window.AppearanceCommitted += SaveSpeechAppearance;
        window.SizeCommitted += SaveSpeechWindowSize;
        window.StopRequested += OnSpeechStopRequested;
        window.PauseRequested += OnSpeechPauseRequested;
        window.ResumeRequested += OnSpeechResumeRequested;
        window.RestartRequested += OnSpeechRestartRequested;
        window.SelectionRequested += OnSpeechSelectionRequested;
        window.Closed += OnSpeechWindowClosed;
        return _speechWindow = window;
    }

    private void SaveSpeechAppearance()
    {
        if (_speechWindow is not { } window || window.Appearance == CaptionAppearance.From(_settings)) return;
        // 拖动只更新预览，收起面板或直接关窗时再落盘，不让连续写配置挡住字幕帧。
        window.Appearance.CopyTo(_settings);
        _mainWindow?.RefreshSpeechAppearance();
        if (!_settingsService.TrySave(_settings)) Trace("未能保存本机字幕外观。");
    }

    private void ApplySpeechPageAppearance()
    {
        _speechWindow?.SetAppearance(_settings);
        if (_settings.IsSpeechAutoWidth) _speechSizePreview?.Close();
        else _speechSizePreview?.SetAppearance(_settings);
    }

    private void SetSpeechSizePreview(CaptionSample? sample)
    {
        if (sample is null)
        {
            _speechSizePreview?.Close();
            return;
        }
        if (_speechSizePreview is not null || _reallyExiting || _imageCoordinator is { IsPicking: true }) return;
        // 结束后可保留全文供复制。此时先切回字幕，否则拖动会保存到全文尺寸。
        if (_speechWindow is { } existing)
        {
            if (_speechStarting is null && _speechCoordinator is null && !existing.IsPaused
                && existing.IsVisible && !existing.IsMovie) existing.ToggleMode();
            return;
        }

        // 预览只接尺寸回调，绝不注册会话操作。完成或离开设置时关闭不会触发 EndSpeechSession。
        var preview = new SpeechWindow { Owner = _mainWindow };
        _speechSizePreview = preview;
        preview.SizeCommitted += SaveSpeechWindowSize;
        preview.Closed += (_, _) =>
        {
            preview.SizeCommitted -= SaveSpeechWindowSize;
            _speechSizePreview = null;
        };
        preview.ShowSizePreview(_settings, sample);
    }

    private void SaveSpeechWindowSize(bool movie, SpeechWindowSize size)
    {
        // 仅在拖边结束时保存。悬停、自动收放、切换视图和系统调整工作区均不覆盖用户尺寸。
        if ((movie ? _settings.SpeechCaptionSize : _settings.SpeechTranscriptSize) == size) return;
        if (movie) _settings.SpeechCaptionSize = size;
        else _settings.SpeechTranscriptSize = size;
        if (!_settingsService.TrySave(_settings)) Trace("未能保存字幕浮窗尺寸。");
    }

    private void OnSpeechWindowClosed(object? sender, EventArgs e)
    {
        if (sender is not SpeechWindow window) return;
        SaveSpeechAppearance();
        window.AppearanceCommitted -= SaveSpeechAppearance;
        window.SizeCommitted -= SaveSpeechWindowSize;
        window.Closed -= OnSpeechWindowClosed;
        window.StopRequested -= OnSpeechStopRequested;
        window.PauseRequested -= OnSpeechPauseRequested;
        window.ResumeRequested -= OnSpeechResumeRequested;
        window.RestartRequested -= OnSpeechRestartRequested;
        window.SelectionRequested -= OnSpeechSelectionRequested;
        // v127: 先停止窗口计时，再清空引用，否则关闭一次就会留一个 DispatcherTimer。
        _speechHiddenForCapture = false;
        EndSpeechSession(null);
        _speechWindow = null;
    }

    private void OnSpeechStopRequested() => EndSpeechSession(null);

    private void OnSpeechRestartRequested() => RequestSpeechSession(resume: false);

    // v98：暂停必须真正结束本轮连接，否则空闲仍占会话时长，还可能按墙钟计费。
    // 窗口保留字幕和已用量，继续时再完成新一轮预检。
    private void OnSpeechPauseRequested() => EndSpeechSession(null, paused: true);

    private void OnSpeechResumeRequested() => RequestSpeechSession(resume: true);

    private void ReportSpeechPreparationFailure(SpeechWindow window, string message)
    {
        window.ReportPreparationFailure(message);
        _tray?.ShowBalloon("语音翻译", message);
        _mainWindow?.SetSpeechState(message, isError: true);
    }

    private void ShowSpeechEndState(string? error, bool paused, bool awaitingTail)
    {
        // 暂停保留累计值供「继续」，结束保留字幕供复制并提供「重新开始」。
        if (paused)
        {
            _speechWindow?.PauseSession();
            var state = _speechWindow?.Mode == SpeechMode.Live ? SpeechWindow.LivePausedText : "已暂停，点「继续」重新开始";
            _mainWindow?.SetSpeechState(state, isError: false);
        }
        else
        {
            _speechWindow?.EndSession(error, awaitingTail);
            _mainWindow?.SetSpeechState(error ?? (awaitingTail ? SpeechWindow.AwaitingTailText : "已结束"), isError: error is not null);
        }

        // 截图期间被临时收起的浮窗，会话结束时必须露出来，否则错误状态永远看不见；
        // 正常截完/取消的回调也会走同一个恢复方法，重复调用无害。
        RestoreSpeechWindowAfterCapture();
    }

    /// <summary>截图期间临时收起语音浮窗：它是 Topmost，落在选区里就会被 BitBlt 一起截进图里。</summary>
    private void HideSpeechWindowForCapture()
    {
        _speechSizePreview?.Close();
        if (_speechWindow is not { IsVisible: true } speech) return;
        _speechHiddenForCapture = true;
        speech.Hide();
    }

    /// <summary>
    /// 选框结束（成功或取消）后把浮窗放回来。用不激活的显示：用户刚离开自己的应用来拖框，
    /// 再被浮窗抢一次焦点会打断他回到原窗口的操作。
    /// </summary>
    private void RestoreSpeechWindowAfterCapture()
    {
        if (!_speechHiddenForCapture) return;
        // 选框还盖着就先不露出来；等 pickFinished 时 picking 已清零，会再走一遍这里恢复。
        if (_imageCoordinator is { IsPicking: true }) return;
        _speechHiddenForCapture = false;
        _speechWindow?.ShowWithoutActivation();
    }

    private void ShowSpeechWindow()
    {
        // 开始语音时用户可能正在打字，用置顶提供可见性，避免抢焦点。
        if (_speechWindow is { IsVisible: false } window) window.ShowWithoutActivation();
    }
}
