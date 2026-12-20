using FastTranslation.App.Speech;
using FastTranslation.Core.Account;
using FastTranslation.Core.Speech;

namespace FastTranslation.App;

public partial class App
{
    private SpeechWindow? _speechWindow;
    private bool _speechHiddenForCapture;

    private SpeechWindow GetOrCreateSpeechWindow()
    {
        if (_speechWindow is { } existing) return existing;

        var window = new SpeechWindow();
        window.SetAppearance(_settings);
        window.AppearanceCommitted += SaveSpeechAppearance;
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
        if (_speechWindow is not { } window || _settings.SpeechBackgroundTransparency == window.BackgroundTransparency
            && _settings.SpeechFontScale == window.FontScale) return;
        // 拖动只更新预览，收起面板或直接关窗时再落盘，不让连续写配置挡住字幕帧。
        _settings.SpeechBackgroundTransparency = window.BackgroundTransparency;
        _settings.SpeechFontScale = window.FontScale;
        _settingsService.Save(_settings);
    }

    private void OnSpeechWindowClosed(object? sender, EventArgs e)
    {
        if (sender is not SpeechWindow window) return;
        SaveSpeechAppearance();
        window.AppearanceCommitted -= SaveSpeechAppearance;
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

    // 日额度可能先于月额度用尽，预检与页面提示必须使用同一份快照。
    private void SetSpeechQuotaHint(AccountUsage usage)
    {
        var monthly = SpeechQuotaGate.DescribeDuration(usage.RemainingMonthlyChars);
        var remaining = usage.RemainingDailyChars is { } daily
            ? $"今天可讲约 {SpeechQuotaGate.DescribeDuration(daily)},本月约 {monthly}"
            : $"本月剩余可讲约 {monthly}";
        _mainWindow?.SetSpeechQuota($"语音按 {SpeechQuotaGate.CharsPerSecond} 字符/秒计费，{remaining}");
    }

    private async Task RefreshSpeechQuotaHintAsync()
    {
        if (_account is not { IsSignedIn: true }) return;
        var usage = await _account.ReadUsageAsync(CancellationToken.None).ConfigureAwait(true);
        if (usage.Succeeded && usage.Value is not null)
        {
            SetSpeechQuotaHint(usage.Value);
        }
    }

    private void ShowSpeechEndState(string? error, bool paused)
    {
        // 暂停保留累计值供「继续」，结束保留字幕供复制并提供「重新开始」。
        if (paused)
        {
            _speechWindow?.PauseSession();
            _mainWindow?.SetSpeechState("已暂停，点「继续」重新开始", isError: false);
        }
        else
        {
            _speechWindow?.EndSession(error);
            _mainWindow?.SetSpeechState(error ?? "已结束", isError: error is not null);
        }

        // 截图期间被临时收起的浮窗，会话结束时必须露出来，否则错误状态永远看不见；
        // 正常截完/取消的回调也会走同一个恢复方法，重复调用无害。
        RestoreSpeechWindowAfterCapture();
    }

    /// <summary>截图期间临时收起语音浮窗：它是 Topmost，落在选区里就会被 BitBlt 一起截进图里。</summary>
    private void HideSpeechWindowForCapture()
    {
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
