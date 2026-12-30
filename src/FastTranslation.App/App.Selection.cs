using System.Runtime.InteropServices;
using System.Windows;
using FastTranslation.Core;
using FastTranslation.Platform.Windows;

namespace FastTranslation.App;

public partial class App
{
    private HotkeyService? _hotkey;
    private WindowsSelectionCapture? _capture;
    private SelectionCoordinator? _coordinator;
    private SelectionToolbar? _toolbar;
    private ResultCardWindow? _card;
    private WriteBackService? _writeBack;
    private CancellationTokenSource? _writeBackCts;
    private bool _captureEnabled = true;
    private CapturedSelection _lastSelection = CapturedSelection.Empty(default);
    private TranslationResult? _lastResult;
    // v138：取词为空的提示 24 小时最多一次（规格 §6.6）。只记在进程内——重启后最多再提示一次，
    // 不值得为一条提示改 settings.json 的存储结构。
    private readonly CaptureEmptyHintThrottle _captureEmptyHint = new();
    private readonly Dictionary<CaptureEmptyReason, long> _gestureHints = [];

    private bool TryInitializeSelection(TranslationService translation)
    {
        _toolbar = new SelectionToolbar();
        _toolbar.CopyClicked += OnToolbarCopy;
        _toolbar.TranslateClicked += OnToolbarTranslate;
        _toolbar.ScreenshotClicked += RunScreenshotTranslation;
        _toolbar.SpeechClicked += RunSpeechTranslation;
        _toolbar.SaveClicked += captured => _ = SaveSpeechSelectionAsync(captured.Text);
        _card = new ResultCardWindow(ReadAloud);
        _card.CopyRequested += OnCopyRequested;
        _card.ReplaceRequested += OnReplaceRequested;
        _card.InsertRequested += OnInsertRequested;
        _card.SaveRequested += OnSaveRequested;
        _card.TargetLanguageRequested += OnCardLanguageRequested;
        _card.RetryRequested += RetrySelection;
        _card.Dismissed += HideSelectionWindows;

        _capture = new WindowsSelectionCapture(
            Dispatcher,
            fallbackEnabled: () => _settings.ClipboardFallbackEnabled && _captureEnabled,
            log: m => System.Diagnostics.Debug.WriteLine(m),
            isExcluded: processName => !_captureEnabled || _account is not { IsSignedIn: true }
                || _imageCoordinator is { IsPicking: true }
                || _settings.ExcludedProcesses.Any(n => string.Equals(n, processName, StringComparison.OrdinalIgnoreCase)),
            isHandledLocally: hwnd => hwnd != 0 && (hwnd == SpeechWindowHandle() || _card.OwnsWindow(hwnd)));
        _writeBack = new WriteBackService(_capture.Reader);
        // 日志落到 %TEMP%\ft-uitest-errors.log：卡片上的「翻译失败,请重试」是兜底文案，
        // 没有这行日志就查不出到底哪一步抛了异常
        _coordinator = new SelectionCoordinator(_capture, this, translation, () => _settings, Trace, ShowCaptureEmptyHint);
        _capture.SelectionToolbarRequested += captured =>
        {
            if (!_captureEnabled) return;
            // v185：未登录不弹工具条——复制与翻译都算使用应用；登录墙期间静默忽略选区，
            // 热键与截图入口各自会引导到账号页。
            if (_account is not { IsSignedIn: true }) return;
            CancelSelection();
            _card?.Hide();
            _toolbar?.ShowAt(captured);
        };
        _capture.RawMouseDown += OnRawMouseDown; // 点击外部时收起工具栏与结果卡
        _capture.GestureUnavailable += ShowGestureHint;
        _capture.MonitorAvailabilityChanged += available =>
        {
            if (!_reallyExiting && _captureEnabled)
                _tray?.ShowBalloon("Fast Translation", available ? "鼠标监听已恢复。"
                    : $"鼠标监听暂时不可用，正在重试。也可用 {_settings.Hotkey} 翻译选区。");
        };
        try
        {
            _capture.Start();
            WindowsSelectionCapture.Diag("hook started");
        }
        catch (InvalidOperationException)
        {
            // v127: 这里 _tray 还没创建，ShowBalloon 只会静默返回。先记下来，
            // 等托盘图标 Show() 之后再提示，否则钩子装失败时用户什么也看不到。
            return false;
        }
        return true;
    }

    private void RegisterSelectionHotkey()
    {
        _hotkey = new HotkeyService();
        _hotkey.Pressed += OnHotkey;
        if (!_hotkey.Register(_settings.Hotkey))
        {
            _settings.Hotkey = "Ctrl+Alt+T";
            // 真正把兜底热键注册上——以前这里只改了标签，
            // 结果一个热键都没生效（bugbot P2）
            _hotkey.Register(_settings.Hotkey);
        }
    }

    private void SetCaptureEnabled(bool enabled, bool fromTray)
    {
        _captureEnabled = enabled;
        if (!enabled) HideSelectionWindows();
        _tray?.SetTooltip(enabled ? "Fast Translation — 取词已开启" : "Fast Translation — 已暂停");
    }

    private void OnRawMouseDown(ScreenPoint point)
    {
        if (_toolbar is not null && _toolbar.ContainsPhysical(point)) return;
        if (_card is not null && _card.ContainsPhysical(point)) return;
        HideSelectionWindows();
    }

    private void HideSelectionWindows()
    {
        _capture?.DiscardPendingToolbarRequest();
        CancelSelection();
        _toolbar?.Hide();
        _card?.Hide();
    }

    private void CancelSelection()
    {
        _coordinator?.CancelPending();
        var writing = _writeBackCts;
        _writeBackCts = null;
        writing?.Cancel();
        _lastResult = null;
        _lastSelection = CapturedSelection.Empty(default);
    }

    // 两种窗互斥。预览拖边同样由本地处理，不能让全局划词再查一次下层窗口。
    private long SpeechWindowHandle() => (_speechWindow ?? _speechSizePreview) is { } window
        ? new System.Windows.Interop.WindowInteropHelper(window).Handle.ToInt64()
        : 0;

    private void OnSpeechSelectionRequested(string text, ScreenPoint point)
    {
        if (!_captureEnabled || _account is not { IsSignedIn: true }) return;
        HideSelectionWindows();
        _toolbar?.ShowAt(new CapturedSelection(text, [], point, CaptureMethod.LocalSelection,
            "FastTranslation", SpeechWindowHandle(), null, IsWritable: false));
    }

    private void OnToolbarCopy(CapturedSelection capture) => _ = RunToolbarActionAsync(capture, copy: true);

    private void OnToolbarTranslate(CapturedSelection capture) => _ = RunToolbarActionAsync(capture, copy: false);

    private Task RunToolbarActionAsync(CapturedSelection capture, bool copy) =>
        _coordinator!.HandleToolbarAsync(ct => PrepareToolbarActionAsync(capture, copy, ct));

    private async Task<CapturedSelection?> PrepareToolbarActionAsync(CapturedSelection capture, bool copy,
        CancellationToken cancellationToken)
    {
        // 有文字但编辑区尚未提供精确选区时，也给本次翻译一次恢复写回的机会。
        WindowsSelectionCapture.Diag(
            $"click action copy={copy} capturedLen={capture.Text.Length} hwnd=0x{capture.SourceWindowHandle:X} method={capture.Method}");
        if (capture.Text.Length == 0 || !copy && _settings.WriteBackEnabled && capture.IsUnverifiedEditor)
            capture = await _capture!.RereadAsync(capture, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrEmpty(capture.Text)
            && capture.Failure is null && _settings.ClipboardFallbackEnabled
            && capture.ReadOnlyHitRuntimeId is null
            && capture.SourceElementRuntimeId is { Length: > 0 }
            && capture.SourceWindowHandle != 0
            && !SelectionCoordinator.IsClipboardRisky(ProcessNameOf(capture.SourceWindowHandle)))
        {
            // 用户在选好文字和点「复制」之间可能切过窗口——
            // 点这个按钮就代表想抓那段文字，所以先把来源窗口
            // 带回前台再按 Ctrl+C（v21：Qwen 页面的兜底）
            // 原本即使来源窗口已是前台也固定等 250ms，点「复制」比直接 Ctrl+C 慢；
            // 只在确实切换了前台时等待落稳，复制时保留 Ctrl+C 已写入的选区文本。
            if (WindowsSelectionCapture.SwitchSourceToForeground(capture.SourceWindowHandle))
                await Task.Delay(200, cancellationToken);
            var fallback = await _capture!.ReadViaClipboardAsync(capture, copy, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (!string.IsNullOrEmpty(fallback.Text) || fallback.Failure is not null) capture = fallback;
        }

        if (capture.Text.Length == 0)
        {
            if (capture.Failure is { } reason) ShowCaptureFailure(reason);
            else if (copy) ToastWindow.Show("没复制到，请重新选择后再试");
            else if (capture.SourceWindowHandle == 0) ShowCaptureFailure(CaptureEmptyReason.SourceChanged);
            else if (capture.ReadOnlyHitRuntimeId is not null || capture.SourceElementRuntimeId is not { Length: > 0 })
                ShowCaptureFailure(CaptureEmptyReason.Unsupported);
            else ShowCaptureFailure(SelectionCoordinator.EmptyReason(_settings, capture.SourceProcessName));
            return null;
        }
        if (!copy) return capture;
        // Ctrl+C 兜底成功后原文已经在剪贴板中。
        if (capture.Method != CaptureMethod.ClipboardFallback)
        {
            try { ClipboardService.SetText(capture.Text); }
            catch (COMException) { ToastWindow.Show("剪贴板被占用，请再试一次"); }
        }
        return null;
    }

    // 鼠标手势只提示已知的权限差和超时，每类每分钟至多一次。受保护字段保持静默。
    private void ShowGestureHint(CaptureEmptyReason reason)
    {
        if (!_captureEnabled || _account is not { IsSignedIn: true } || _imageCoordinator is { IsPicking: true }) return;
        var now = Environment.TickCount64;
        if (_gestureHints.TryGetValue(reason, out var previous) && now - previous < 60_000) return;
        _gestureHints[reason] = now;
        ShowCaptureFailure(reason);
    }

    private void ShowCaptureEmptyHint(CaptureEmptyReason reason)
    {
        // 热键空选区按原规则限频，明确的超时、权限或来源变化每次都应说明。
        if (reason is CaptureEmptyReason.ClipboardDisabled or CaptureEmptyReason.ClipboardNoText
            or CaptureEmptyReason.ClipboardRisky && !_captureEmptyHint.ShouldShow()) return;
        ShowCaptureFailure(reason);
    }

    private void ShowCaptureFailure(CaptureEmptyReason reason)
    {
        if (reason == CaptureEmptyReason.Protected)
        {
            ToastWindow.Show("此处可能包含受保护的内容，已停止取词。");
            return;
        }
        var message = reason switch
        {
            CaptureEmptyReason.HigherPrivilege when !WindowPrivilege.IsElevated =>
                "该窗口权限更高。可在「设置 → 取词与写回」选择以管理员身份重启。",
            CaptureEmptyReason.HigherPrivilege => "该窗口的权限高于当前进程，无法读取选区。",
            CaptureEmptyReason.ReadTimeout => "应用响应超时，请重新划选。若仍无响应，可用截图翻译。",
            CaptureEmptyReason.SourceChanged => "原选区已变化或窗口已切换，请重新划选。",
            CaptureEmptyReason.Unsupported => "这个控件没有提供可读取的选区，可框选画面翻译。",
            CaptureEmptyReason.ClipboardDisabled => "没有读到选区。可在「设置 → 取词与写回」开启剪贴板兜底。",
            CaptureEmptyReason.ClipboardRisky => "为避免中断终端命令，已跳过自动复制。可框选画面翻译。",
            CaptureEmptyReason.ClipboardBusy => "剪贴板正在使用或无法安全还原，已跳过自动复制。",
            _ => "应用没有返回选中的文字，请重新划选或使用截图翻译。",
        };
        ToastWindow.Show(message, "截图翻译", RunScreenshotTranslation);
    }

    private static string ProcessNameOf(long hwnd)
    {
        try
        {
            if (hwnd == 0) return string.Empty;
            Win32Process.GetWindowThreadProcessId((IntPtr)hwnd, out var pid);
            if (pid == 0) return string.Empty;
            using var process = System.Diagnostics.Process.GetProcessById((int)pid);
            return process.ProcessName;
        }
        catch (Exception)
        {
            // 读取选区期间来源应用可能已退出，取不到名称时保留原先的空值语义。
            return string.Empty;
        }
    }

    private static class Win32Process
    {
        [DllImport("user32.dll")]
        public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);
    }

    private void OnHotkey()
    {
        if (!_captureEnabled || !_startupResolved) return;
        // v185/v186：未登录时热键只负责把独立登录弹窗带到前台，不再去取词
        if (_account is not { IsSignedIn: true })
        {
            ShowAuthWindow();
            ToastWindow.Show("未登录：先登录后再使用。", "去登录", ShowAuthWindow);
            return;
        }
        // v110: 选框遮罩盖着屏幕时不能取词——读到的是遮罩本身，剪贴板兜底还会向遮罩发 Ctrl+C，
        // 而且任何因此亮出来的工具条都会落进待截画面。前台进程判断是第二道防线。
        if (_imageCoordinator is { IsPicking: true }) return;
        var fgHandle = Win32Facade.GetForegroundWindowHandle();
        if (fgHandle == 0) return;
        // v110: 前台是我们自己的窗口时不取词——否则语音字幕、结果卡或设置页输入框里的文字
        // 会被当成选区；读不到时剪贴板兜底还会向自家窗口发 Ctrl+C，并顺手关掉结果卡。
        Win32Process.GetWindowThreadProcessId((IntPtr)fgHandle, out var fgPid);
        if (fgPid == (uint)Environment.ProcessId) return;
        // 解析真正的前台进程：名字为空会绕过终端保护
        //（IsClipboardRisky），让 Ctrl+C 杀掉正在运行的命令（bugbot P1）
        var fgProcess = ProcessNameOf(fgHandle);
        var point = Win32Facade.PrimaryScreenCenter();
        HideSelectionWindows();
        _ = _coordinator!.HandleTriggerAsync(new TriggerEvent(
            TriggerKind.Hotkey, point, fgHandle, fgProcess, Environment.TickCount64));
    }

    private void OnCardLanguageRequested(string code)
    {
        if (_coordinator is null || _lastSelection.Text.Length == 0 || code == _settings.TargetLanguage) return;
        if (code != "auto" && !LanguageCatalog.TryGet(code, out _)) return;
        var previous = _settings.TargetLanguage;
        _settings.TargetLanguage = code;
        _mainWindow?.RefreshTargetLanguage(previous);
        if (!_settingsService.TrySave(_settings)) ToastWindow.Show("翻译方向仅本次生效，未能保存到本机。");
        _ = _coordinator.TranslateCapturedAsync(_lastSelection);
    }

    private void RetrySelection()
    {
        if (_coordinator is not null && _lastResult is { Error: not null } && _lastSelection.Text.Length > 0)
            _ = _coordinator.TranslateCapturedAsync(_lastSelection);
    }

    private void OnCopyRequested()
    {
        if (_lastResult is { Succeeded: true })
        {
            try
            {
                ClipboardService.SetText(_lastResult.TranslatedText);
                _card?.ShowCopied();
            }
            catch (COMException)
            {
                ToastWindow.Show("剪贴板被占用，请再试一次");
            }
        }
    }

    private async void OnReplaceRequested() => await WriteBackAsync(replace: true);

    private async void OnInsertRequested() => await WriteBackAsync(replace: false);

    private async Task WriteBackAsync(bool replace)
    {
        if (_lastResult is not { Succeeded: true } result || !_lastSelection.CanWriteBack
            || !_settings.WriteBackEnabled || _writeBackCts is not null) return;
        var source = _lastSelection;
        using var cts = _writeBackCts = new CancellationTokenSource();
        WriteBackOutcome outcome;
        try
        {
            var activeCard = _card?.OwnsWindow(Win32Facade.GetForegroundWindowHandle()) == true;
            if (activeCard && !_card!.ReturnFocusToSource(source)) outcome = WriteBackOutcome.AbortedForeground;
            else
            {
                _card?.Hide();
                if (activeCard) await Task.Delay(100, cts.Token);
                outcome = replace
                    ? await _writeBack!.ReplaceAsync(source, result.TranslatedText, cts.Token)
                    : await _writeBack!.InsertAsync(source, result.TranslatedText, cts.Token);
            }
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { return; }
        catch (Exception ex)
        {
            Trace($"writeback: {ex}");
            outcome = WriteBackOutcome.Failed;
        }
        finally
        {
            if (ReferenceEquals(_writeBackCts, cts)) _writeBackCts = null;
        }
        if (cts.IsCancellationRequested || !ReferenceEquals(result, _lastResult)) return;
        _card?.CompleteWriteBack(outcome, result, source, ResultDirection(result));
        if (outcome is WriteBackOutcome.Replaced or WriteBackOutcome.Inserted)
        {
            // 请求前已收起卡片。成功只结束本次会话，不再打断原输入框。
            _lastResult = null;
            _lastSelection = CapturedSelection.Empty(default);
            return;
        }

        // 切换译文语言也不能再向已失效的选区写入。
        _lastSelection = source with { IsWritable = false, IsUnverifiedEditor = false };
    }

    public void ShowLoading(string previewText, CapturedSelection source)
    {
        // 首次翻译和连续改方向都复用同一选区，只有成功结果才能提供复制、保存或写回。
        _lastSelection = source;
        _lastResult = null;
        _toolbar?.Hide();
        var target = LanguagePolicy.DetectTarget(TextNormalization.Normalize(previewText), _settings.TargetLanguage);
        _card?.ShowLoading(previewText, source, FormatDirection(_settings.SourceLanguage, previewText, target));
    }

    public void ShowCard(TranslationResult result, CapturedSelection source)
    {
        _lastSelection = source;
        _lastResult = result;
        _toolbar?.Hide();
        _card?.ShowResult(result, source, ResultDirection(result), _settings.WriteBackEnabled);
    }

    private string? ResultDirection(TranslationResult result)
    {
        if (!result.Succeeded) return null;
        // 本地词典能确定单词的源语言，在线翻译的自动模式仍按原文置信度显示。
        var source = result.Dictionary is null ? _settings.SourceLanguage : result.SourceLanguage;
        return FormatDirection(source, result.RequestText, result.TargetLanguage);
    }

    private static string FormatDirection(string source, string text, string target) =>
        $"{SourceLanguageDetector.DisplaySource(source, text)} → {LanguageCatalog.DisplayNameForApiName(target)}";

    public void ShowTransientError(string message)
    {
        _lastResult = null;
        _card?.ShowResult(new TranslationResult(string.Empty, string.Empty, "auto", "auto", string.Empty, 0, false)
            { Error = new TranslationError(TranslationErrorCode.Unknown, message) },
            CapturedSelection.Empty(WindowsSelectionCapture.CurrentCursorPoint()));
    }

    public void HideCard() => _card?.Hide();
}
