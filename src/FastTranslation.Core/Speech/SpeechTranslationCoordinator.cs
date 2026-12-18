using System.Net.WebSockets;

namespace FastTranslation.Core.Speech;

/// <summary>语音会话状态机:Idle → Connecting → Streaming → Finishing → Idle,任何致命错误进 Failed。</summary>
public enum SpeechCoordinatorState { Idle, Connecting, Streaming, Finishing, Failed }

/// <summary>
/// 语音翻译会话编排:音频进环形缓冲、ready 后按序送往传输层、句子转交字幕服务、
/// 断线自动重连一次并按序重放未确认音频。只依赖 Core 抽象,不碰 WPF——界面通过事件订阅。
/// </summary>
public sealed class SpeechTranslationCoordinator : IAsyncDisposable
{
    private const int ReadyTimeoutMs = 10_000;
    // v222：缩短已采集音频排队等下一拍的时间，不改变 PCM 块、协议和单写者约束。
    private const int PumpPeriodMs = 40;
    private const int ReplaySeconds = 2;
    private const int ConnectingStopTimeoutMs = 2_000;
    private const int TailStopTimeoutMs = 5_000;

    private readonly ISpeechTransport _transport;
    private readonly SpeechTranscriptService _subtitles;
    private readonly Action<SpeechTranscriptLine> _onLineUpdated;
    private readonly TimeProvider _time;
    private readonly Queue<byte[]> _audio = new();
    private readonly object _gate = new();

    private volatile SpeechCoordinatorState _state = SpeechCoordinatorState.Idle;
    private readonly CancellationTokenSource _ending = new();
    private SpeechSessionOptions _options = new(16_000);
    private ITimer? _pump;
    private TaskCompletionSource<bool> _ready;
    private int _bufferBytes;
    private int _bufferCapacityBytes;
    private byte[]? _inflight;
    private int _maxSentenceId = -1;
    private int? _sentenceIdOffset = 0;
    private bool _reconnected;
    // 两拍泵之间重入标记。弱网时单块发送可能超过一拍，没有它时两个循环会同时发送，
    // ClientWebSocket 只允许一个发送在途，后到的那块抛 InvalidOperationException 后丢失。
    private readonly SemaphoreSlim _writer = new(1, 1);
    // 断线前的累计用量。服务端每个 WebSocket 会话各自从 0 计费，重连后新会话的 usage
    // 必须叠加这个基数，否则「已用 N 字符」会停在断线前的值。
    private double _usageBase;

    public SpeechTranslationCoordinator(ISpeechTransport transport, SpeechTranscriptService subtitles, TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(transport);
        ArgumentNullException.ThrowIfNull(subtitles);
        _transport = transport;
        _subtitles = subtitles;
        _time = time ?? TimeProvider.System;
        _ready = CreateReadySource();
        _transport.Received += OnTransportEvent;
        // v143：lambda 直接挂事件后 DisposeAsync 无法退订，协调器会被字幕服务反过来钉住。
        // 存成字段，退出时按同一个委托退订。
        _onLineUpdated = line => TranscriptUpdated?.Invoke(line);
        _subtitles.LineUpdated += _onLineUpdated;
    }

    public event Action<SpeechTranscriptLine>? TranscriptUpdated;
    public event Action<string>? Failed;
    public event Action<double>? UsageObserved;

    public SpeechCoordinatorState State => _state;
    /// <summary>同传结束后未收到上游收尾确认，尾句可能仍是草稿。</summary>
    public bool HasUnconfirmedTail { get; private set; }
    public double SessionSeconds { get; private set; }

    /// <summary>采集线程的音频入口;缓冲上限按「最近 ReplaySeconds 秒」计,超出丢最旧。</summary>
    public void PushAudio(byte[] block)
    {
        ArgumentNullException.ThrowIfNull(block);
        bool wake;
        lock (_gate)
        {
            wake = _state == SpeechCoordinatorState.Streaming && _audio.Count == 0;
            _audio.Enqueue(block);
            _bufferBytes += block.Length;
            while (_bufferBytes > _bufferCapacityBytes && _audio.Count > 1)
                _bufferBytes -= _audio.Dequeue().Length;
        }
        // v225：同传从空队列转为有数据时即唤醒，不让采集线程等网络或再等一拍。
        // 仍共用单写锁；若撞上上一轮退出，周期泵和停止前的排空都会接走未发包。
        if (wake) _ = Task.Run(DrainAudioCycle);
    }

    public async Task StartAsync(SpeechSessionOptions options, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
        // PCM16 单声道:每秒字节数 = 采样率×2;重放窗口按这个换算。
        _bufferCapacityBytes = options.SourceRate * 2 * ReplaySeconds;
        _state = SpeechCoordinatorState.Connecting;
        _ready = CreateReadySource();
        try
        {
            await _transport.ConnectAsync(options, ct).ConfigureAwait(false);
        }
        catch (InvalidOperationException ex)
        {
            // 传输层主动抛的 InvalidOperationException 带业务文案(额度用完/服务未开),原样上屏
            OnFatal(ex.Message);
            return;
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException)
        {
            OnFatal("无法连接语音服务,请稍后再试。");
            return;
        }

        if (!await WaitReadyAsync(ct).ConfigureAwait(false))
            return;
        EnterStreaming();
    }

    public async Task StopAsync()
    {
        if (_state is not (SpeechCoordinatorState.Streaming or SpeechCoordinatorState.Connecting))
            return;
        var flush = _state == SpeechCoordinatorState.Streaming;
        HasUnconfirmedTail = flush;
        _state = SpeechCoordinatorState.Finishing;
        _ending.Cancel();
        _pump?.Dispose();
        _pump = null;
        try
        {
            // v224：停止必须排在最后一块 PCM 之后。用同一把写锁等在途发送，不与计时器争写。
            using var timeout = new CancellationTokenSource(flush ? TailStopTimeoutMs : ConnectingStopTimeoutMs);
            await _writer.WaitAsync(timeout.Token).ConfigureAwait(false);
            try
            {
                if (flush) await DrainAudioCoreAsync(SpeechCoordinatorState.Finishing, timeout.Token).ConfigureAwait(false);
                await _transport.StopAsync(timeout.Token).ConfigureAwait(false);
            }
            finally
            {
                _writer.Release();
            }
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or IOException)
        {
            // 服务端可能已先关连接;stop 发不出去不改变「会话已结束」的事实。
        }
        _state = SpeechCoordinatorState.Idle;
    }

    public async ValueTask DisposeAsync()
    {
        _transport.Received -= OnTransportEvent;
        _subtitles.LineUpdated -= _onLineUpdated;
        _ending.Cancel();
        _pump?.Dispose();
        _pump = null;
        try
        {
            if (_state == SpeechCoordinatorState.Streaming)
                await _transport.StopAsync(CancellationToken.None)
                    .WaitAsync(TimeSpan.FromMilliseconds(ConnectingStopTimeoutMs)).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is WebSocketException or TimeoutException)
        {
            // 释放路径:停不下来就放着,连接由传输层自己的超时回收。
        }
        finally
        {
            _ending.Dispose();
            await _transport.DisposeAsync().ConfigureAwait(false);
        }
    }

    private void OnTransportEvent(SpeechTransportEvent e)
    {
        // v224：结束超时也要保留草稿，但不能把关连接本身当成尾句已确认。
        if (e.Kind == SpeechTransportKind.Finished && _state == SpeechCoordinatorState.Finishing)
        {
            HasUnconfirmedTail = false;
            return;
        }
        // 停止时上游仍在回传尾句。只让本连接的同传文本和用量穿过收尾状态，不再重连。
        if (_state is not (SpeechCoordinatorState.Connecting or SpeechCoordinatorState.Streaming)
            && !(_state == SpeechCoordinatorState.Finishing
                && e.Kind is SpeechTransportKind.Caption or SpeechTransportKind.Usage)) return;
        switch (e.Kind)
        {
            case SpeechTransportKind.Ready:
                // v226：旧同传网关忽略新目标且不回显语言，实际上只译成中文。不能在用户选了其他语种时开始送音。
                if (!string.Equals(e.TargetLanguage ?? LiveTargetCodes.Default,
                        _options.LiveTargetLanguage, StringComparison.Ordinal))
                {
                    OnFatal("网关未确认所选目标语言，请更新网关后重试。");
                    return;
                }
                _ready.TrySetResult(true);
                break;
            case SpeechTransportKind.Caption:
                // v222：有的连接从 0 编号，且断线前最后一行可能仍是草稿。新连接首帧必须排在它后面。
                var offset = _sentenceIdOffset ??= Math.Max(0, _maxSentenceId + (e.SentenceId == 0 ? 1 : 0));
                var id = e.SentenceId + offset;
                _maxSentenceId = Math.Max(id, _maxSentenceId);
                _subtitles.SubmitCaption(id, e.Text, e.Target, e.IsFinal, e.Cue);
                break;
            case SpeechTransportKind.Usage:
                // 服务端 usage 是单条连接的累计值;断线重连后从 0 重新计，所以要加基数。
                // 仍然取 max，防同一连接内的乱序帧把显示值拉回去。
                if (_usageBase + e.Seconds > SessionSeconds)
                {
                    SessionSeconds = _usageBase + e.Seconds;
                    UsageObserved?.Invoke(SessionSeconds);
                }
                break;
            case SpeechTransportKind.Error:
                OnFatal(string.IsNullOrEmpty(e.Message) ? e.Code : e.Message);
                break;
        }
    }

    private async Task<bool> WaitReadyAsync(CancellationToken ct)
    {
        try
        {
            return await _ready.Task.WaitAsync(TimeSpan.FromMilliseconds(ReadyTimeoutMs), ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            OnFatal("语音服务未就绪,请稍后再试。");
            return false;
        }
        catch (OperationCanceledException)
        {
            // 外部取消:调用方决定后续;这里把状态留在 Connecting,不再启动泵。
            return false;
        }
    }

    private void EnterStreaming()
    {
        if (_state != SpeechCoordinatorState.Connecting || _ending.IsCancellationRequested) return;
        _state = SpeechCoordinatorState.Streaming;
        _pump = _time.CreateTimer(_ => _ = DrainAudioCycle(), null, TimeSpan.Zero, TimeSpan.FromMilliseconds(PumpPeriodMs));
    }

    private async Task DrainAudioCycle()
    {
        if (!await _writer.WaitAsync(0).ConfigureAwait(false))
            return;
        try
        {
            await DrainAudioCoreAsync(SpeechCoordinatorState.Streaming, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // v143：定时器回调是 `_ = DrainAudioCycle()`，异常没人观察，会话会永远停在
            // Streaming 而字幕不再更新。传输层的断线有专门分支处理，这里兜住其余未预期异常，
            // 在仍在推流时按致命错误收起并通知 UI。
            if (_state == SpeechCoordinatorState.Streaming)
            {
                OnFatal("语音发送中断，请重新开始。");
            }
        }
        finally
        {
            _writer.Release();
        }
    }

    private async Task DrainAudioCoreAsync(SpeechCoordinatorState sendingState, CancellationToken ct)
    {
        while (_state == sendingState)
        {
            var block = _inflight;
            if (block is null)
            {
                lock (_gate)
                {
                    if (!_audio.TryDequeue(out block))
                        return;
                    _bufferBytes -= block.Length;
                }
            }
            _inflight = null;
            try
            {
                await _transport.SendAudioAsync(block, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is WebSocketException or IOException)
            {
                // 发送失败即断线;块留在 _inflight,重连成功后第一拍先送它,顺序不乱。
                _inflight = block;
                await HandleConnectionLostAsync().ConfigureAwait(false);
                return;
            }
        }
    }

    private async Task HandleConnectionLostAsync()
    {
        if (_state != SpeechCoordinatorState.Streaming)
            return;
        _pump?.Dispose();
        _pump = null;
        // 只自动重连一次:第二次断说明网络真的坏了,让用户自己重开会话。
        if (_reconnected)
        {
            OnFatal("语音连接中断。");
            return;
        }
        _reconnected = true;
        _usageBase = SessionSeconds;
        _sentenceIdOffset = null;
        _state = SpeechCoordinatorState.Connecting;
        _ready = CreateReadySource();
        var token = _ending.Token;
        try
        {
            await _transport.ConnectAsync(_options, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // 用户在重连期间结束了会话，不能重新启动音频泵。
            return;
        }
        catch (Exception ex) when (ex is WebSocketException or InvalidOperationException)
        {
            OnFatal("语音重连失败,请检查网络后重试。");
            return;
        }
        if (!await WaitReadyAsync(token).ConfigureAwait(false))
            return;
        EnterStreaming();
        // 泵重启后第一拍会把 _inflight 与缓冲里最近 2 秒按原序重放。
    }

    private void OnFatal(string message)
    {
        if (_ending.IsCancellationRequested) return;
        _ready.TrySetResult(false);
        _pump?.Dispose();
        _pump = null;
        _state = SpeechCoordinatorState.Failed;
        Failed?.Invoke(message);
    }

    private static TaskCompletionSource<bool> CreateReadySource()
        => new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>测试钩子:手动跑一拍泵,不等真定时器。</summary>
    internal Task DrainAudioForTestAsync() => DrainAudioCycle();
}
