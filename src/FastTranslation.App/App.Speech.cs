using System.Windows.Threading;
using FastTranslation.App.Speech;
using FastTranslation.Core.Speech;
using SpeechMode = FastTranslation.Core.Speech.SpeechMode;
using FastTranslation.Platform.Windows;

namespace FastTranslation.App;

public partial class App
{
    private const int SpeechPcmSampleRate = 16_000;

    private HotkeyService? _speechHotkey;
    private SpeechTranslationCoordinator? _speechCoordinator;
    private LocalSpeechTrace? _speechTrace;
    private SpeechTranscriptService? _speechSubtitles;
    // v127: 预检要等一次网络往返，这期间 _speechCoordinator 还是 null。没有这个标志时
    // 连按热键/连点开始会再走一遍启动，后一次覆盖前一次的 coordinator 与采集线程，
    // 前一条 WS 会话继续按秒计费却再也停不下来。
    private CancellationTokenSource? _speechStarting;
    private Task? _speechConnecting;
    private Task _speechEnding = Task.CompletedTask;
    private WindowsReadAloud? _readAloud;

    // 三个入口复用同一通道。设备重绑时采集对象会暂时为空，仍要由会话状态守住回环。
    private WindowsReadAloud ReadAloud => _readAloud ??= new WindowsReadAloud(
        () => _reallyExiting || _speechStarting is not null || _speechCoordinator is not null
            || _speechCapture is not null || !_speechEnding.IsCompleted,
        message => ToastWindow.Show(message));

    // v210: 会话代次。结束/重启都会递增，启动流程在每个 await 之后核对它，
    // 避免预检期间用户关窗/登出后浮窗自己回来继续计费。
    private long _speechGeneration;

    private void OnSpeechHotkeyPressed()
    {
        // v244：只有热键是开始/结束开关；工具条和托盘仍可以在不打断采集时唤起字幕窗。
        if (_speechCoordinator is { State: SpeechCoordinatorState.Streaming })
            EndSpeechSession(null);
        else
            RunSpeechTranslation();
    }

    private void RunSpeechTranslation()
    {
        // v110: 截图选框期间不能开语音、也不能把已收起的语音浮窗叫回来——它是 Topmost，
        // 亮出来就会落进随后 BitBlt 截取的那块画面。这里不弹提示：任何新窗口都会被同样截进去。
        if (_imageCoordinator is { IsPicking: true }) return;
        if (_speechCoordinator is not null || _speechStarting is not null)
        {
            if (_speechCoordinator is null)
            {
                _mainWindow?.SetSpeechState("正在准备语音会话…", isError: false);
                return;
            }
            // 已在会话中：把浮窗带到前台，再点一次就靠浮窗上的「结束」收尾。
            // 连接中的会话不能写成「进行中」，否则状态行会比实际早一步。
            ShowSpeechWindow();
            _mainWindow?.SetSpeechState(
                _speechCoordinator.State == SpeechCoordinatorState.Streaming
                    ? "语音翻译进行中，字幕在浮窗"
                    : "正在连接语音服务…",
                isError: false);
            return;
        }
        if (_speechWindow is { IsPaused: true })
        {
            // 暂停期间再按热键/托盘 = 接着讲。不能当全新会话：那会把留着字幕的窗口清空(v98)
            ShowSpeechWindow();
            OnSpeechResumeRequested();
            return;
        }
        RequestSpeechSession(resume: false);
    }

    private void RequestSpeechSession(bool resume)
    {
        if (_reallyExiting || !_startupResolved || _speechCoordinator is not null || _speechStarting is not null
            || _imageCoordinator is { IsPicking: true }) return;
        if (_account is not { IsSignedIn: true } account)
        {
            _tray?.ShowBalloon("语音翻译", "语音翻译按秒计费，先登录账号再开始");
            _mainWindow?.SetSpeechState("先登录账号再开始", isError: true);
            ToastWindow.Show("未登录：语音翻译按秒计费，先登录后再开始。", "去登录", ShowAuthWindow);
            return;
        }
        _mainWindow?.SetSpeechState(resume ? "正在恢复语音会话…" : "正在准备语音会话…", isError: false);
        _mainWindow?.SetSpeechTargetLocked(true);
        _ = StartSpeechSessionAsync(account, resume);
    }

    private async Task StartSpeechSessionAsync(AccountCoordinator account, bool resume)
    {
        using var starting = new CancellationTokenSource();
        _speechStarting = starting;
        var generation = Interlocked.Increment(ref _speechGeneration);
        try
        {
            var window = GetOrCreateSpeechWindow();
            // 配额要查网络。先给浮窗一个可关闭的准备态，重开时留着上一轮的字幕供复制。
            var mode = resume ? window.Mode : _settings.SpeechMode;
            var target = mode == SpeechMode.Standard ? _settings.SpeechStandardTargetLanguage : _settings.SpeechLiveTargetLanguage;
            window.PrepareSession(mode, resume ? window.LiveTargetLanguage : target);
            // 先占住准备态再停声，避免用户在等待设备退出时重新开始朗读。
            await ReadAloud.StopAllAsync().WaitAsync(starting.Token).ConfigureAwait(true);
            // 服务端还可能占着上一轮的额度和并发位，等旧传输与采集退出再预检。
            await _speechEnding.WaitAsync(starting.Token).ConfigureAwait(true);
            await StartSpeechSessionCoreAsync(account, window, resume, generation, starting.Token).ConfigureAwait(true);
        }
        catch (OperationCanceledException) when (starting.IsCancellationRequested)
        {
            // 关窗、退出或登出已结束准备态，取消旧请求后无需再更新界面。
        }
        catch (Exception ex)
        {
            Trace($"speech start failed: {ex.GetType().Name}: {ex.Message}");
            if (generation == Volatile.Read(ref _speechGeneration))
            {
                EndSpeechSession("语音启动失败，请稍后重试。");
            }
        }
        finally
        {
            _speechStarting = null;
            _mainWindow?.SetSpeechTargetLocked(_speechCoordinator is not null || _speechWindow is { IsPaused: true });
        }
    }

    private async Task StartSpeechSessionCoreAsync(AccountCoordinator account, SpeechWindow window,
        bool resume, long generation, CancellationToken cancellationToken)
    {
        // 额度预检必须查服务端会查的每一个桶（月度 + 免费档的日额度），
        // 判定收在 SpeechQuotaGate 里，免得窗口开了、会话建了才开始 429
        var accountGeneration = account.SessionGeneration;
        var usage = await account.ReadUsageAsync(cancellationToken).ConfigureAwait(true);
        // v210: 预检是一次网络往返；这期间用户可能关掉浮窗、登出或切号。
        // 旧流程恢复后照样新建浮窗并开始计费，看起来像「关了又自己回来」。
        if (generation != Volatile.Read(ref _speechGeneration)
            || !ReferenceEquals(_account, account) || accountGeneration != account.SessionGeneration
            || !account.IsSignedIn)
        {
            return;
        }
        if (!usage.Succeeded || usage.Value is null)
        {
            ReportSpeechPreparationFailure(window, "暂时读不到额度信息，请稍后再试");
            return;
        }
        account.UsageRefresh.Publish(usage);
        if (SpeechQuotaGate.Refusal(usage.Value, window.Mode) is { } refusal)
        {
            ReportSpeechPreparationFailure(window, refusal);
            return;
        }
        await ConnectSpeechSessionAsync(account, window, resume, SpeechQuotaGate.Rate(usage.Value, window.Mode), cancellationToken).ConfigureAwait(true);
    }

    private async Task ConnectSpeechSessionAsync(AccountCoordinator account, SpeechWindow window,
        bool resume, int rate, CancellationToken cancellationToken)
    {
        // 协调器持有并释放传输层；字幕要保留到末句确认后再由收尾流程释放。
        var gateway = new Uri(account.GatewayBaseUrl);
        var trace = gateway.IsLoopback
            ? LocalSpeechTrace.Open(Environment.GetEnvironmentVariable(LocalSpeechTrace.EnvironmentKey),
                SpeechSide.Desktop, window.Mode == SpeechMode.Standard) : null;
        var transport = new GatewaySpeechTransport(
            async () => account.IsSignedIn
                ? await account.GetAccessTokenAsync(cancellationToken).ConfigureAwait(false)
                : null,
            gateway,
            account.DeviceFingerprint,
            _gatewayHttp) { SpeechTrace = trace };
        var options = new SpeechSessionOptions(
            SourceRate: SpeechPcmSampleRate,
            MaxSentences: _settings.SpeechMaxSentences,
            LiveTargetLanguage: window.LiveTargetLanguage, Mode: window.Mode, QuotedCharsPerSecond: rate);
        var subtitles = new SpeechTranscriptService(options);
        var coordinator = new SpeechTranslationCoordinator(transport, subtitles);
        _speechSubtitles = subtitles;
        _speechCoordinator = coordinator;
        _speechTrace = window.SpeechTrace = trace;
        BindSpeechCallbacks(coordinator, subtitles);

        // 连接期间也能关闭浮窗。收尾要等这次启动退出，再释放传输，避免 WebSocket 建到已释放的协调器中。
        var connecting = coordinator.StartAsync(options, cancellationToken);
        _speechConnecting = connecting;
        // 预检已通过。握手中只进入协调器已有的两秒队列，ready 和费率核对通过前不发音。
        var live = window.Mode == SpeechMode.Live;
        if (live && coordinator.State == SpeechCoordinatorState.Connecting && !cancellationToken.IsCancellationRequested)
            StartSpeechCapture();
        await connecting.ConfigureAwait(true);
        // 失败原因已由 Failed 事件交给 EndSpeechSession，不能再用泛化文案覆盖。
        if (ReferenceEquals(_speechCoordinator, coordinator) && coordinator.State == SpeechCoordinatorState.Streaming)
        {
            _speechConnecting = null;
            window.LiveMonitor = coordinator.LiveMonitor;
            if (resume) window.ResumeSession();
            else window.BeginSession();
            BeginSpeechHistory(subtitles, options, resume);
            if (_speechCapture is null && Volatile.Read(ref _speechCaptureRestarting) == 0) StartSpeechCapture();
            _mainWindow?.SetSpeechSession(window);
            _mainWindow?.SetSpeechState($"{window.ModeName}进行中，字幕在浮窗", isError: false);
        }
    }

    private void BindSpeechCallbacks(SpeechTranslationCoordinator coordinator, SpeechTranscriptService subtitles)
    {
        // v210: 事件可能来自已经被替换掉的旧会话（暂停后很快继续），必须核对身份，
        // 否则旧会话的失败/用量会作用到新会话上。
        void ShowCurrent(SpeechTranscriptLine line)
        {
            if (!ReferenceEquals(_speechCoordinator, coordinator)) return;
            _speechTrace?.Text(SpeechPoint.Dispatch, line.Source, line.Target, line.SentenceId, line.IsFinal);
            _speechWindow?.ShowLine(line, _settings.SpeechMaxSentences);
        }
        coordinator.TranscriptUpdated += subtitles.CreateLiveDisplayHandler(
            action => Dispatcher.BeginInvoke(DispatcherPriority.Render, action), ShowCurrent);
        coordinator.LiveResumeChanged += hint => Dispatcher.BeginInvoke(DispatcherPriority.Render, () =>
        {
            if (ReferenceEquals(_speechCoordinator, coordinator)) _speechWindow?.NotifyLiveResume(hint);
        });
        coordinator.Failed += message => Dispatcher.BeginInvoke(() =>
        {
            if (!ReferenceEquals(_speechCoordinator, coordinator)) return;
            EndSpeechSession(message);
        });
        coordinator.UsageObserved += _ => Dispatcher.BeginInvoke(
            DispatcherPriority.Background,
            () =>
            {
                if (!ReferenceEquals(_speechCoordinator, coordinator)) return;
                _speechWindow?.SetUsage(coordinator.SessionBillableChars);
            });
    }

    private void EndSpeechSession(string? error, bool paused = false)
    {
        _pendingHistory?.Session.StopClock();
        // v210: 结束即作废所有在途启动/恢复流程，预检回来时不再建新会话。
        var generation = Interlocked.Increment(ref _speechGeneration);
        _speechStarting?.Cancel();
        var coordinator = _speechCoordinator;
        var connecting = _speechConnecting;
        var resampler = _speechResampler;
        var subtitles = _speechSubtitles;
        _speechCoordinator = null;
        _speechConnecting = null;
        _speechResampler = null;
        var capture = _speechCapture;
        _speechCapture = null;
        if (resampler is not null && coordinator is not null) FlushSpeechTail(resampler, coordinator);
        var trace = _speechTrace;
        trace?.Mark(new(error is null ? SpeechPoint.Stop : SpeechPoint.Error));
        _speechTrace = null;
        var captureEnding = StopSpeechCaptureAsync(capture);

        var awaitingTail = !paused && error is null && subtitles is not null
            && _speechWindow is not null
            && coordinator is { State: SpeechCoordinatorState.Streaming };
        // 收尾可能同步完成，先画出等待态，避免把已经到达的确认又覆盖掉。
        ShowSpeechEndState(error, paused, awaitingTail);
        var connectionEnding = Task.CompletedTask;
        if (coordinator is not null && subtitles is not null && _speechWindow is { } window)
        {
            connectionEnding = FinishSpeechSessionAsync(coordinator, connecting, subtitles, window, generation, paused, awaitingTail);
            subtitles = null;
        }
        else if (coordinator is not null)
        {
            // v127：先停传再释放，不能让 DisposeAsync 提前释放 StopAsync 仍在访问的连接。
            connectionEnding = StopThenDisposeAsync(coordinator, connecting);
        }
        if (capture is not null || coordinator is not null)
        {
            _speechEnding = ObserveSessionEndAsync(Task.WhenAll(_speechEnding, captureEnding, connectionEnding), generation, trace);
        }

        if (!paused)
        {
            _mainWindow?.SetSpeechSession(null);
            FinishSpeechHistory();
        }
        _speechSubtitles = null;
        _mainWindow?.SetSpeechTargetLocked(paused);
        subtitles?.Dispose();
    }

    /// <summary>收尾失败时记录日志，旧会话的错误不应覆盖下一轮的准备状态。</summary>
    private async Task ObserveSessionEndAsync(Task cleanup, long generation, LocalSpeechTrace? trace)
    {
        try
        {
            await cleanup.ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            Trace($"speech stop failed: {ex.GetType().Name}: {ex.Message}");
            if (generation != Volatile.Read(ref _speechGeneration)) return;
            const string message = "语音结束失败，请重新开始语音翻译。";
            _speechWindow?.EndSession(message);
            _mainWindow?.SetSpeechState(message, isError: true);
        }
        finally
        {
            // WebSocket 释放后还有一次尾句快照补画。等本轮显示完成再关日志，不影响下一轮。
            if (trace is not null)
            {
                if (_speechWindow?.SpeechTrace == trace) _speechWindow.SpeechTrace = null;
                await trace.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    // 连接中途被取消仍要停止并释放；停止本身失败也不能跳过释放。
    private static async Task StopThenDisposeAsync(SpeechTranslationCoordinator coordinator, Task? connecting)
    {
        try
        {
            if (connecting is not null) await connecting.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // 点击关闭会取消尚未完成的连接，随后正常释放会话。
        }
        finally
        {
            try
            {
                await coordinator.StopAsync().ConfigureAwait(false);
            }
            finally
            {
                await coordinator.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private async Task FinishSpeechSessionAsync(SpeechTranslationCoordinator coordinator, Task? connecting,
        SpeechTranscriptService subtitles, SpeechWindow window, long generation, bool paused, bool awaitingTail)
    {
        // v224：结束采集后仍需接收尾句；只在窗口仍属本轮时补齐快照，重开不接收旧轮结果。
        using (subtitles)
        {
            await StopThenDisposeAsync(coordinator, connecting).ConfigureAwait(true);
            if (!ReferenceEquals(window, _speechWindow)
                || generation != Volatile.Read(ref _speechGeneration) && !(paused && window.IsPaused)) return;
            foreach (var line in subtitles.Snapshot())
                window.ShowLine(line, _settings.SpeechMaxSentences);
            if (coordinator.SessionBillableChars > 0)
                window.CompleteSessionUsage(coordinator.SessionBillableChars);
            if (generation != Volatile.Read(ref _speechGeneration)) return;
            // 结算回执到达后再读余额，预留还未归还时不能把最大占用显示成实际消费。
            if (coordinator.SessionBillableChars > 0 && _account is { IsSignedIn: true } account)
            {
                account.UsageRefresh.Reset();
                if (_mainWindow?.IsVisible == true) account.UsageRefresh.EnsureLoaded();
            }
            if (coordinator.HasUnconfirmedTail)
            {
                window.ReportIncompleteTail();
                _mainWindow?.SetSpeechState("语音结束时未收到确认，最后一句可能不完整。", isError: true);
            }
            else if (awaitingTail)
            {
                window.ConfirmTail();
                _mainWindow?.SetSpeechState("已结束", isError: false);
            }
        }
    }
}
