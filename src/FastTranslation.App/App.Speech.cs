using System.Runtime.InteropServices;
using System.Windows.Threading;
using FastTranslation.App.Speech;
using FastTranslation.Core.Account;
using FastTranslation.Core.Audio;
using FastTranslation.Core.Speech;
using FastTranslation.Platform.Windows;

namespace FastTranslation.App;

public partial class App
{
    private HotkeyService? _speechHotkey;
    private SpeechTranslationCoordinator? _speechCoordinator;
    private SpeechTranscriptService? _speechSubtitles;
    private WasapiLoopbackCapture? _speechCapture;
    private AudioResampler? _speechResampler;
    private SpeechWindow? _speechWindow;
    private bool _speechHiddenForCapture;
    // v127: 预检要等一次网络往返，这期间 _speechCoordinator 还是 null。没有这个标志时
    // 连按热键/连点开始会再走一遍启动，后一次覆盖前一次的 coordinator 与采集线程，
    // 前一条 WS 会话继续按秒计费却再也停不下来。
    private CancellationTokenSource? _speechStarting;
    private Task? _speechConnecting;
    private Task _speechEnding = Task.CompletedTask;

    // v210: 会话代次。结束/重启都会递增，启动流程在每个 await 之后核对它，
    // 避免预检期间用户关窗/登出后浮窗自己回来继续计费。
    private long _speechGeneration;

    // v210: 设备连续失效会并发触发两次重建，两个采集线程共用非线程安全的重采样器。
    private int _speechCaptureRestarting;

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

    private async Task StartSpeechSessionAsync(AccountCoordinator account, bool resume)
    {
        using var starting = new CancellationTokenSource();
        _speechStarting = starting;
        var generation = Interlocked.Increment(ref _speechGeneration);
        try
        {
            var window = GetOrCreateSpeechWindow();
            // 配额要查网络。先给浮窗一个可关闭的准备态，重开时留着上一轮的字幕供复制。
            window.PrepareSession(resume ? window.LiveTargetLanguage : _settings.SpeechLiveTargetLanguage);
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
        var usage = await account.ReadUsageAsync(cancellationToken).ConfigureAwait(true);
        // v210: 预检是一次网络往返；这期间用户可能关掉浮窗、登出或切号。
        // 旧流程恢复后照样新建浮窗并开始计费，看起来像「关了又自己回来」。
        if (generation != Volatile.Read(ref _speechGeneration)
            || !ReferenceEquals(_account, account)
            || !account.IsSignedIn)
        {
            return;
        }
        if (!usage.Succeeded || usage.Value is null)
        {
            ReportSpeechPreparationFailure(window, "暂时读不到额度信息，请稍后再试");
            return;
        }
        SetSpeechQuotaHint(usage.Value);
        if (SpeechQuotaGate.Refusal(usage.Value) is { } refusal)
        {
            ReportSpeechPreparationFailure(window, refusal);
            return;
        }
        await ConnectSpeechSessionAsync(account, window, resume, cancellationToken).ConfigureAwait(true);
    }

    private void ReportSpeechPreparationFailure(SpeechWindow window, string message)
    {
        window.ReportPreparationFailure(message);
        _tray?.ShowBalloon("语音翻译", message);
        _mainWindow?.SetSpeechState(message, isError: true);
    }

    private async Task ConnectSpeechSessionAsync(AccountCoordinator account, SpeechWindow window,
        bool resume, CancellationToken cancellationToken)
    {
        // 协调器持有并释放传输层；字幕要保留到末句确认后再由收尾流程释放。
        var transport = new GatewaySpeechTransport(
            async () => account is { IsSignedIn: true } a
                ? await a.GetAccessTokenAsync(cancellationToken).ConfigureAwait(false)
                : null,
            new Uri(GatewayBaseUrl()),
            account.DeviceFingerprint,
            _gatewayHttp);
        var options = new SpeechSessionOptions(
            SourceRate: 16000,
            MaxSentences: _settings.SpeechMaxSentences,
            LiveTargetLanguage: window.LiveTargetLanguage);
        var subtitles = new SpeechTranscriptService(options);
        var coordinator = new SpeechTranslationCoordinator(transport, subtitles);
        _speechSubtitles = subtitles;
        _speechCoordinator = coordinator;
        // v210: 事件可能来自已经被替换掉的旧会话（暂停后很快继续），必须核对身份，
        // 否则旧会话的失败/用量会作用到新会话上。
        void ShowCurrent(SpeechTranscriptLine line)
        {
            if (!ReferenceEquals(_speechCoordinator, coordinator)) return;
            _speechWindow?.ShowLine(line, _settings.SpeechMaxSentences);
        }
        coordinator.TranscriptUpdated += subtitles.CreateLiveDisplayHandler(
            action => Dispatcher.BeginInvoke(DispatcherPriority.Render, action), ShowCurrent);
        coordinator.Failed += message => Dispatcher.BeginInvoke(() =>
        {
            if (!ReferenceEquals(_speechCoordinator, coordinator)) return;
            EndSpeechSession(message);
        });
        // 服务端按 max(秒,MinBilledSeconds)×CharsPerSecond 记额度，这里必须同口径换算成「已用 N 字符」
        coordinator.UsageObserved += seconds => Dispatcher.BeginInvoke(
            DispatcherPriority.Background,
            () =>
            {
                if (!ReferenceEquals(_speechCoordinator, coordinator)) return;
                _speechWindow?.SetUsage((long)(Math.Max(seconds, SpeechQuotaGate.MinBilledSeconds) * SpeechQuotaGate.CharsPerSecond));
            });

        // 连接期间也能关闭浮窗。收尾要等这次启动退出，再释放传输，避免 WebSocket 建到已释放的协调器中。
        var connecting = coordinator.StartAsync(options, cancellationToken);
        _speechConnecting = connecting;
        await connecting.ConfigureAwait(true);
        // 失败时 coordinator 已经通过 Failed 事件把具体原因（服务未开/额度用尽/连不上）
        // 交给 EndSpeechSession，这里不要再写一条泛化错误把它盖掉。
        if (ReferenceEquals(_speechCoordinator, coordinator) && coordinator.State == SpeechCoordinatorState.Streaming)
        {
            _speechConnecting = null;
            if (resume) window.ResumeSession();
            else window.BeginSession();
            StartSpeechCapture();
            _mainWindow?.SetSpeechState("实时同传进行中，字幕在浮窗", isError: false);
        }
    }

    private AudioResampler CreateSpeechResampler(int sampleRate, int channels) =>
        new(sampleRate, channels, boostQuietSpeech: true);

    // 回环采集：设备给的是混音格式（典型 48k×2ch float32），重采样成 16k mono PCM16 喂给协调器。
    // 独立成方法是为了设备切换时只重建采集，字幕与网络连接都保得住
    private void StartSpeechCapture()
    {
        var capture = new WasapiLoopbackCapture();
        _speechCapture = capture;
        capture.Started += format =>
        {
            if (!ReferenceEquals(_speechCapture, capture)) return;
            _speechResampler = CreateSpeechResampler(format.SampleRate, format.Channels);
        };
        capture.DataAvailable += block =>
        {
            // 旧采集线程收尾前还可能再送一块数据，不能灌进新会话。
            if (!ReferenceEquals(_speechCapture, capture)) return;
            PumpSpeechAudio(block);
        };
        // v79: 切换默认播放设备时旧回环会话必然失效——重建采集而不是结束会话，
        // 用户感知只是字幕停顿一秒多
        capture.DeviceInvalidated += () => Dispatcher.BeginInvoke(() =>
        {
            if (!ReferenceEquals(_speechCapture, capture)) return;
            Observe(RestartSpeechCaptureAsync(), "切换音频设备后恢复失败");
        });
        capture.Failed += ex => Dispatcher.BeginInvoke(() =>
        {
            if (!ReferenceEquals(_speechCapture, capture)) return;
            // 用户只需要知道「声音没采到」，WASAPI 的英文异常留给诊断日志。
            Trace($"speech capture failed: {ex.GetType().Name}: {ex.Message}");
            EndSpeechSession("系统声音采集失败，请检查音频设备后重试。");
        });
        capture.Start();
    }

    private async Task RestartSpeechCaptureAsync()
    {
        if (_speechCoordinator is not { } coordinator) return;
        // 蓝牙耳机/扩展坞切换端点会连续触发 DeviceInvalidated；没有防重入时
        // 两个任务各自在 1.5 秒后建一条采集，前一条线程和 COM 对象就泄漏了。
        if (Interlocked.Exchange(ref _speechCaptureRestarting, 1) == 1) return;
        try
        {
            var stale = _speechCapture;
            _speechCapture = null;
            _speechResampler = null;
            var staleEnding = stale is null ? Task.CompletedTask : Task.Run(stale.Dispose);
            // 给音频引擎留出端点切换的时间；设备失效后立刻重开常常拿不到新端点
            await Task.WhenAll(Task.Delay(1500), staleEnding).ConfigureAwait(true);
            // 设备切换期间可能已经结束并重开，旧回调不能替换新一轮的采集器。
            if (!ReferenceEquals(_speechCoordinator, coordinator)) return;
            StartSpeechCapture();
        }
        finally
        {
            Volatile.Write(ref _speechCaptureRestarting, 0);
        }
    }

    // 免费档的日额度通常比月度先到顶。只报「本月还能讲几分钟」会让人在开场被拒时
    // 完全想不通（本月明明还剩六千字符），所以两个窗口都报出来。
    private void SetSpeechQuotaHint(AccountUsage usage)
    {
        // v109: 50 字符/秒下免费档一天只有 2,000 字符（40 秒），按分钟整除会显示「0 分钟」，
        // 所以时长交给 SpeechQuotaGate.DescribeDuration，秒/分钟按实际大小选。
        var monthly = SpeechQuotaGate.DescribeDuration(usage.RemainingMonthlyChars);
        var text = usage.RemainingDailyChars is { } daily
            ? $"语音按 {SpeechQuotaGate.CharsPerSecond} 字符/秒计费，今天可讲约 {SpeechQuotaGate.DescribeDuration(daily)},本月约 {monthly}"
            : $"语音按 {SpeechQuotaGate.CharsPerSecond} 字符/秒计费，本月剩余可讲约 {monthly}";
        _mainWindow?.SetSpeechQuota(text);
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

    // 采集线程回调：float32 混音块 → 下混+线性插值+PCM16 → 推给协调器环形缓冲
    private void PumpSpeechAudio(byte[] block)
    {
        var resampler = _speechResampler;
        var coordinator = _speechCoordinator;
        if (resampler is null || coordinator is null) return;
        var floats = MemoryMarshal.Cast<byte, float>(block);
        var output = new byte[resampler.MaxOutputBytes(floats.Length)];
        var written = resampler.Process(floats, output);
        if (written > 0) coordinator.PushAudio(output.AsSpan(0, written));
    }

    private void OnSpeechStopRequested() => EndSpeechSession(null);

    private void OnSpeechRestartRequested() => RequestSpeechSession(resume: false);

    /// <summary>
    /// 暂停 = 真的结束这条 WS 会话，而不是挂着连接不采集。理由（v98，服务端实测口径）：
    /// 服务端给会话设的是墙钟硬顶 <c>CancelAfter(sessionSeconds)</c>，空闲期照常计时，暂停白吃会话寿命；
    /// 更要命的是收尾有两条记账路径——一条 usage 帧都没收到时按<b>整段墙钟</b>兜底（v81 防「连上就砍」白嫖），
    /// 开局就暂停、一句没说的那段会被全记到额度上（免费档一次会话上限 100 秒 = 当日全部额度）。
    /// 代价：每轮重开多付一次最短计费保底（5 秒 = 100 字符）。
    /// </summary>
    private void OnSpeechPauseRequested() => EndSpeechSession(null, paused: true);

    // 暂停期间额度可能已变化，所以「继续」也走完整预检。
    private void OnSpeechResumeRequested() => RequestSpeechSession(resume: true);

    /// <summary>观察后台任务的异常。</summary>
    /// <remarks>fire-and-forget 的 Task 无人 await 时异常会被静默丢弃，语音链路一静默失败用户只看到窗口一直转圈，
    /// 所以统一收口到 EndSpeechSession 显示原因。</remarks>
    private void Observe(Task task, string failureMessage)
    {
        var generation = Volatile.Read(ref _speechGeneration);
        _ = task.ContinueWith(
            t =>
            {
                var ex = t.Exception!.GetBaseException();
                // 任务链里的异常文本可能是英文 .NET 消息或空引用，界面只给可行动的中文结论。
                Trace($"speech task failed: {failureMessage}: {ex.GetType().Name}: {ex.Message}");
                Dispatcher.BeginInvoke(() =>
                {
                    // 设备重绑失败可能晚于用户重开，不得把新一轮也关掉。
                    if (generation == Volatile.Read(ref _speechGeneration))
                        EndSpeechSession(failureMessage + "，请稍后重试。");
                });
            },
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted,
            TaskScheduler.Default);
    }

    /// <summary>收尾失败时记录日志，旧会话的错误不应覆盖下一轮的准备状态。</summary>
    private async Task ObserveSessionEndAsync(Task cleanup, long generation)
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
    }

    /// <summary>先停传再释放。两步串行执行，原因见 <see cref="EndSpeechSession"/> 的调用处。</summary>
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

    private async Task FinishLiveSessionAsync(SpeechTranslationCoordinator coordinator, Task? connecting,
        SpeechTranscriptService subtitles, SpeechWindow window, long generation, bool paused)
    {
        // v224：结束已解除采集和常规 UI 回调，但同传还要收尾句。这条路径不发 MT，
        // 只在旧窗口仍属本轮时补齐一次快照；快速继续会等本任务结束才启动下一条连接。
        using (subtitles)
        {
            await StopThenDisposeAsync(coordinator, connecting).ConfigureAwait(true);
            if (!ReferenceEquals(window, _speechWindow)
                || generation != Volatile.Read(ref _speechGeneration) && !(paused && window.IsPaused)) return;
            foreach (var line in subtitles.Snapshot())
                window.ShowLine(line, _settings.SpeechMaxSentences);
            if (paused && coordinator.SessionSeconds > 0)
                window.CompletePausedUsage((long)(Math.Max(coordinator.SessionSeconds, SpeechQuotaGate.MinBilledSeconds)
                    * SpeechQuotaGate.CharsPerSecond));
            if (coordinator.HasUnconfirmedTail && generation == Volatile.Read(ref _speechGeneration))
            {
                window.ReportIncompleteTail();
                _mainWindow?.SetSpeechState("同传结束时未收到确认，最后一句可能不完整。", isError: true);
            }
        }
    }

    private void EndSpeechSession(string? error, bool paused = false)
    {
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
        var captureEnding = StopSpeechCaptureAsync(capture);

        var connectionEnding = Task.CompletedTask;
        if (coordinator is not null && subtitles is not null && _speechWindow is { } window)
        {
            connectionEnding = FinishLiveSessionAsync(coordinator, connecting, subtitles, window, generation, paused);
            subtitles = null;
        }
        else if (coordinator is not null)
        {
            // v127: StopAsync 与 DisposeAsync 不能并发。Dispose 会释放传输层的 CTS 与
            // WebSocket，而 Stop 还在等 CloseAsync 并在 finally 里碰同一个 CTS，结果抛
            // ObjectDisposedException，Observe 把它当成会话失败，用户刚点「结束」就看见
            // 一条红字。串成「停完再释放」，两者都不阻塞 UI 线程。
            connectionEnding = StopThenDisposeAsync(coordinator, connecting);
        }
        if (capture is not null || coordinator is not null)
        {
            _speechEnding = ObserveSessionEndAsync(Task.WhenAll(_speechEnding, captureEnding, connectionEnding), generation);
        }

        _speechSubtitles = null;
        _mainWindow?.SetSpeechTargetLocked(paused);
        subtitles?.Dispose();
        ShowSpeechEndState(error, paused);
    }

    private static void FlushSpeechTail(AudioResampler resampler, SpeechTranslationCoordinator coordinator)
    {
        // 重采样器内部还压着不足一块的样本（最多 100ms），收尾时补发一次，
        // 否则每段话的尾巴都会被吞掉，字幕末尾缺字。
        try
        {
            var tail = new byte[resampler.MaxOutputBytes(1600 * 4)];
            var count = resampler.Flush(tail);
            if (count > 0) coordinator.PushAudio(tail.AsSpan(0, count));
        }
        catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException)
        {
            // 协调器已进入 Finishing 时 PushAudio 会拒绝，收尾补发失败不影响结束流程
        }
    }

    private static Task StopSpeechCaptureAsync(WasapiLoopbackCapture? capture)
    {
        if (capture is null) return Task.CompletedTask;
        // Stop() 内部 Join 等采集线程退出（最多 2s）。这是 UI 线程，同步等会把窗口冻住，
        // 所以甩到后台；采集线程之后的回调因 _speechResampler/_speechCoordinator 已置空而直接返回
        return Task.Run(() =>
        {
            try
            {
                capture.Stop();
                capture.Dispose();
            }
            catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException)
            {
                // 采集设备已被拔掉或已释放时 Stop/Dispose 会抛，收尾阶段吞掉
            }
        });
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
