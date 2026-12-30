namespace FastTranslation.Core;

/// <summary>取词为空的原因，决定提示文案与动作（规格 §L4）。</summary>
public enum CaptureEmptyReason
{
    /// <summary>剪贴板兜底被用户关掉了——引导去设置打开。</summary>
    ClipboardDisabled,

    /// <summary>终端等宿主不能按 Ctrl+C——引导用截图翻译。</summary>
    ClipboardRisky,

    /// <summary>按了 Ctrl+C，但应用没有把选中的文字写进剪贴板。</summary>
    ClipboardNoText,
    HigherPrivilege,
    ReadTimeout,
    SourceChanged,
    Unsupported,
    Protected,
    ClipboardBusy,
}

/// <summary>
/// 流程核心：触发 → 取词（UIA，失败走剪贴板兜底）→ 翻译 → 展示。
/// 平台相关的部分靠注入；本类从不直接碰 Win32/WPF。
/// M0 定下的规则：取词为空保持安静；点击工具条重新取词；
/// 翻译错误显示在结果卡上；写回只在用户主动操作时发生。
/// </summary>
public sealed class SelectionCoordinator : IDisposable
{
    private readonly ISelectionCapture _capture;
    private readonly IResultPresenter _presenter;
    private readonly TranslationService _translation;
    private readonly Func<AppSettings> _settings;
    private readonly Action<string>? _log;
    private readonly Action<CaptureEmptyReason>? _captureEmptyHint;

    // 网关读到响应头之后，正文流可能迟迟不结束。整个划词请求仍需有独立的等待上限。
    internal TimeSpan TranslationTimeout { get; init; } = TimeSpan.FromSeconds(60);

    private CancellationTokenSource? _sessionCts;

    /// <summary>取词或翻译尚未结束时，宿主应推迟会退出进程的应用内更新。</summary>
    public bool IsBusy => Volatile.Read(ref _sessionCts) is not null;

    public SelectionCoordinator(
        ISelectionCapture capture,
        IResultPresenter presenter,
        TranslationService translation,
        Func<AppSettings> settings,
        Action<string>? log = null,
        Action<CaptureEmptyReason>? captureEmptyHint = null)
    {
        _capture = capture;
        _presenter = presenter;
        _translation = translation;
        _settings = settings;
        _log = log;
        _captureEmptyHint = captureEmptyHint;
        _capture.TriggerRaised += OnTriggerRaised;
    }

    private void OnTriggerRaised(TriggerEvent trigger)
    {
        _ = HandleTriggerAsync(trigger);
    }

    /// <summary>
    /// 翻译一段已取到的选区文本（工具条入口）。新调用会取消任何在途会话——
    /// 快速连续触发绝不能被静默丢弃（用户反馈过这个问题）。
    /// </summary>
    public Task TranslateCapturedAsync(CapturedSelection selection) =>
        HandleToolbarAsync(_ => Task.FromResult<CapturedSelection?>(selection));

    /// <summary>从工具条点击时开始计入会话。操作只需复制或已自行反馈时返回 null。</summary>
    public Task HandleToolbarAsync(Func<CancellationToken, Task<CapturedSelection?>> prepare) =>
        RunSessionAsync((_, token) => prepare(token), null);

    /// <summary>浮层关闭或开始新划选时，中止旧取词和翻译。会话自己负责释放令牌。</summary>
    public void CancelPending() => ReplaceSession(null);

    private void ReplaceSession(CancellationTokenSource? next)
    {
        var old = Interlocked.Exchange(ref _sessionCts, next);
        try { old?.Cancel(); }
        catch (ObjectDisposedException) { /* 上一次取词已在交换后完成并释放。 */ }
        catch (AggregateException ex) { _log?.Invoke($"selection cancellation: {ex.InnerExceptions.Count} callbacks failed"); }
    }

    public Task HandleTriggerAsync(TriggerEvent trigger)
    {
        if (IsExcluded(trigger.SourceProcessName, _settings())) return Task.CompletedTask;
        return RunSessionAsync((settings, token) => CaptureAsync(trigger, settings, token), trigger.SourceProcessName);
    }

    public static CaptureEmptyReason EmptyReason(AppSettings settings, string processName)
    {
        if (!settings.ClipboardFallbackEnabled) return CaptureEmptyReason.ClipboardDisabled;
        return IsClipboardRisky(processName)
            ? CaptureEmptyReason.ClipboardRisky
            : CaptureEmptyReason.ClipboardNoText;
    }

    private async Task RunSessionAsync(Func<AppSettings, CancellationToken, Task<CapturedSelection?>> prepare, string? triggerProcess)
    {
        var cts = new CancellationTokenSource();
        ReplaceSession(cts);
        try
        {
            var settings = _settings();
            // 工具条重读和热键取词都可能很慢，调用顺序必须按用户点击而非完成时间决定。
            var selection = await prepare(settings, cts.Token);
            if (cts.IsCancellationRequested || selection is null) return;
            if (selection.Text.Length == 0)
            {
                _presenter.HideCard();
                if (triggerProcess is not null) _captureEmptyHint?.Invoke(selection.Failure ?? EmptyReason(settings, triggerProcess));
                return;
            }

            _presenter.ShowLoading(selection.Text, selection);
            var result = await TranslateWithTimeoutAsync(selection.Text, settings, cts.Token);
            if (cts.Token.IsCancellationRequested) return;
            _presenter.ShowCard(result with { RequestText = selection.Text }, selection);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            // 被取代或正在关闭——不需要展示
        }
        catch (OperationCanceledException)
        {
            _presenter.ShowTransientError("读取选区中断，请重新划选");
        }
        catch (Exception ex)
        {
            _log?.Invoke($"coordinator error: {ex.Message}");
            if (!cts.IsCancellationRequested) _presenter.ShowTransientError("翻译失败,请重试");
        }
        finally
        {
            Interlocked.CompareExchange(ref _sessionCts, null, cts);
            cts.Dispose();
        }
    }

    private async Task<TranslationResult> TranslateWithTimeoutAsync(string text, AppSettings settings, CancellationToken ct)
    {
        using var request = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            var translation = _translation.TranslateSelectionAsync(text, settings, request.Token);
            return await translation.WaitAsync(TranslationTimeout, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is TimeoutException or OperationCanceledException)
        {
            // 只有用户取消、切换选区才静默退出。传输层中断时仍需结束加载，且不能自动重发可能已计费的请求。
            request.Cancel();
            var reason = ex is TimeoutException ? "等待译文超时" : "翻译中断，未收到结果";
            return new TranslationResult(text, "", settings.SourceLanguage, settings.TargetLanguage, settings.Model, 0, false)
            {
                Error = new TranslationError(TranslationErrorCode.GatewayResultUnavailable, reason),
            };
        }
    }

    private async Task<CapturedSelection?> CaptureAsync(TriggerEvent trigger, AppSettings settings, CancellationToken ct)
    {
        var selection = await _capture.ReadSelectionAsync(trigger, ct);
        ct.ThrowIfCancellationRequested();
        if (!string.IsNullOrEmpty(selection.Text)) return selection;

        if (selection.Failure is not null || selection.SourceWindowHandle == 0) return selection;
        if (selection.ReadOnlyHitRuntimeId is not null) return selection with { Failure = CaptureEmptyReason.Unsupported };
        if (!settings.ClipboardFallbackEnabled || IsClipboardRisky(trigger.SourceProcessName)) return selection;

        // 剪贴板快照需要回到调用方的 STA 线程，保留取词时的控件标识供重新定位。
        var fallback = await _capture.ReadViaClipboardAsync(selection, ct).ConfigureAwait(false);
        return string.IsNullOrEmpty(fallback.Text) && fallback.Failure is null ? selection : fallback;
    }

    private static bool IsExcluded(string processName, AppSettings settings)
    {
        if (string.IsNullOrEmpty(processName)) return false;
        foreach (var excluded in settings.ExcludedProcesses)
        {
            if (string.Equals(excluded, processName, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    /// <summary>在控制台宿主里 Ctrl+C 就是 SIGINT——那里绝不能模拟按键。</summary>
    public static bool IsClipboardRisky(string processName) => processName.Trim().ToLowerInvariant() is
        "windowsterminal" or "wt" or "cmd" or "powershell" or "pwsh" or "conhost" or "openconsole";

    public void Dispose()
    {
        _capture.TriggerRaised -= OnTriggerRaised;
        CancelPending();
    }
}
