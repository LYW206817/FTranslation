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
    // v248：按样本而非回调数合包。设备周期和重采样余数都不固定，不能假定每四次就是 40 ms。
    private const int PacketMs = 40;
    private const int ReplayPackets = 2_000 / PacketMs;
    private static readonly TimeSpan PacketDuration = TimeSpan.FromMilliseconds(PacketMs);
    private static readonly TimeSpan AudioWriteTimeout = TimeSpan.FromSeconds(2);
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
    private byte[] _partial = [];
    private int _filled;
    private long _lastInput;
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
    private long _charsBase;
    private int _rate;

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
        _onLineUpdated = line =>
        {
            LiveMonitor?.ObserveLine(line);
            TranscriptUpdated?.Invoke(line);
        };
        _subtitles.LineUpdated += _onLineUpdated;
    }

    public event Action<SpeechTranscriptLine>? TranscriptUpdated;
    /// <summary>同传再开口的预告编号，与本连接下一条字幕共用偏移。断线时以 null 撤销，不推进历史。</summary>
    public event Action<LiveResume?>? LiveResumeChanged;
    public event Action<string>? Failed;
    public event Action<double>? UsageObserved;

    public SpeechCoordinatorState State => _state;
    public LiveSpeechMonitor? LiveMonitor { get; private set; }
    /// <summary>同传结束后未收到上游收尾确认，尾句可能仍是草稿。</summary>
    public bool HasUnconfirmedTail { get; private set; }
    public double SessionSeconds { get; private set; }
    /// <summary>各连接的计费字符相加；单独应用各自的最低时长与确认费率。</summary>
    public long SessionBillableChars { get; private set; }

    /// <summary>采集线程的音频入口。输入为单声道 PCM16，返回后允许复用原缓冲。</summary>
    public void PushAudio(byte[] block)
    {
        ArgumentNullException.ThrowIfNull(block);
        PushAudio(block.AsSpan());
    }

    /// <summary>把重采样器的输出直接合入本轮的音频包，不为每次采集另切一份数组。</summary>
    public void PushAudio(ReadOnlySpan<byte> block)
    {
        bool wake;
        lock (_gate)
        {
            if (block.IsEmpty || _state is not (SpeechCoordinatorState.Streaming or SpeechCoordinatorState.Connecting))
                return;

            var wasEmpty = _audio.Count == 0;
            _lastInput = _time.GetTimestamp();
            while (!block.IsEmpty)
            {
                var count = Math.Min(_partial.Length - _filled, block.Length);
                block[..count].CopyTo(_partial.AsSpan(_filled));
                block = block[count..];
                _filled += count;
                if (_filled != _partial.Length) continue;
                LiveMonitor?.ObservePacket(_partial);
                _audio.Enqueue(_partial);
                _partial = new byte[_filled];
                _filled = 0;
                if (_audio.Count > ReplayPackets) _audio.Dequeue();
            }
            // 缓冲上限仍是最近两秒，未满包也要算在内。
            if (_filled > 0 && _audio.Count == ReplayPackets) _audio.Dequeue();
            wake = wasEmpty && _audio.Count != 0 && _state == SpeechCoordinatorState.Streaming;
        }
        // 合满立即唤醒唯一的写入者，不再额外等待一拍。
        if (wake) _ = Task.Run(DrainAudioCycle);
    }

    public async Task StartAsync(SpeechSessionOptions options, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
        LiveMonitor = options.Mode == SpeechMode.Live && options.SourceRate == 16000 ? new LiveSpeechMonitor() : null;
        var samples = checked(options.SourceRate * PacketMs) / 1000;
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(samples, nameof(options.SourceRate));
        _partial = new byte[samples * sizeof(short)];
        _state = SpeechCoordinatorState.Connecting;
        _ready = CreateReadySource();
        await ConnectAndStartAsync(ct).ConfigureAwait(false);
    }

    private async Task ConnectAndStartAsync(CancellationToken ct)
    {
        try
        {
            await _transport.ConnectAsync(_options, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // 关闭或暂停取消的是本轮会话，预检自己的超时则必须进入失败态。
            return;
        }
        catch (InvalidOperationException ex) when (!_reconnected)
        {
            // 传输层主动抛的 InvalidOperationException 带业务文案(额度用完/服务未开),原样上屏
            OnFatal(ex.Message);
            return;
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or HttpRequestException
            or IOException or InvalidOperationException or TimeoutException)
        {
            OnFatal(_reconnected ? "语音重连失败，请检查网络后重试。" : "无法连接语音服务,请稍后再试。");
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
        LiveResumeChanged = null;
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
                ConfirmReady(e);
                break;
            case SpeechTransportKind.SpeechResumed:
                if (_options.Mode == SpeechMode.Live && _state == SpeechCoordinatorState.Streaming && e.SentenceId > 0)
                {
                    var next = (long)e.SentenceId + (_sentenceIdOffset ?? Math.Max(0, _maxSentenceId));
                    if (next <= _maxSentenceId || next > int.MaxValue) break;
                    var starts = e.StartsNewStream && e.SwitchWaitMs is >= 0;
                    if (starts) LiveMonitor?.Reset((int)next);
                    LiveResumeChanged?.Invoke(new LiveResume((int)next, e.SwitchWaitMs) { StartsNewStream = starts });
                }
                break;
            case SpeechTransportKind.Caption:
                // v222：有的连接从 0 编号，且断线前最后一行可能仍是草稿。新连接首帧必须排在它后面。
                var offset = _sentenceIdOffset ??= Math.Max(0, _maxSentenceId + (e.SentenceId == 0 ? 1 : 0));
                var id = e.SentenceId + offset;
                _maxSentenceId = Math.Max(id, _maxSentenceId);
                _subtitles.SubmitCaption(id, e.Text, e.Target, e.IsFinal, e.Cue, e.Recovered, e.IsAfterGap);
                break;
            case SpeechTransportKind.Usage:
                // 服务端 usage 是单条连接的累计值;断线重连后从 0 重新计，所以要加基数。
                // 仍然取 max，防同一连接内的乱序帧把显示值拉回去。
                if (_usageBase + e.Seconds > SessionSeconds)
                {
                    SessionSeconds = _usageBase + e.Seconds;
                    SessionBillableChars = _charsBase + (long)(Math.Max(e.Seconds, SpeechQuotaGate.MinBilledSeconds) * _rate);
                    UsageObserved?.Invoke(SessionSeconds);
                }
                break;
            case SpeechTransportKind.Error:
                OnFatal(string.IsNullOrEmpty(e.Message) ? e.Code : e.Message);
                break;
        }
    }

    private void ConfirmReady(SpeechTransportEvent e)
    {
        // v226：旧同传网关忽略新目标且不回显语言，实际上只译成中文。不能在用户选了其他语种时开始送音。
        if ((_options.Mode == SpeechMode.Standard && e.TargetLanguage is null)
            || !string.Equals(e.TargetLanguage ?? LiveTargetCodes.Default,
                _options.LiveTargetLanguage, StringComparison.Ordinal))
        {
            OnFatal("网关未确认所选目标语言，请更新网关后重试。");
            return;
        }
        // v257：预检后若刚好换了权益（或重连到旧网关），报价变化必须重开确认，不能先送音。
        // 仅旧实时入口可能不回显折算率；它只能按旧口径使用。
        if ((_options.Mode == SpeechMode.Standard && e.CharsPerSecond is null)
            || (e.CharsPerSecond ?? SpeechQuotaGate.CharsPerSecond) != _options.QuotedCharsPerSecond
            || _options.QuotedCharsPerSecond <= 0)
        {
            OnFatal("语音额度折算已变化或未确认，请刷新后重新开始。");
            return;
        }
        _rate = _options.QuotedCharsPerSecond;
        _ready.TrySetResult(true);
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
        if (_reconnected) LiveMonitor?.Reset(_maxSentenceId);
        _state = SpeechCoordinatorState.Streaming;
        _pump = _time.CreateTimer(_ => _ = DrainAudioCycle(), null, TimeSpan.Zero, PacketDuration);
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
            // 发送泵也负责重连。两种状态都要处理意外异常，否则泵已停而界面仍显示采集中。
            if (_state is SpeechCoordinatorState.Streaming or SpeechCoordinatorState.Connecting)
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
            var block = _inflight ?? TakeAudio(sendingState == SpeechCoordinatorState.Finishing);
            if (block is null) return;
            _inflight = null;
            // 正常推流的一次挂起写入不能占住写锁，收尾仍使用本轮停止的总时限。
            using var sendTimeout = sendingState == SpeechCoordinatorState.Streaming
                ? new CancellationTokenSource(AudioWriteTimeout, _time)
                : null;
            try
            {
                await _transport.SendAudioAsync(block, sendTimeout?.Token ?? ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is WebSocketException or IOException ||
                ex is OperationCanceledException && sendTimeout?.IsCancellationRequested == true)
            {
                // 已报错的包沿用断线重试。超时包可能已到服务端，仅继续发送后续缓冲音频。
                if (sendTimeout?.IsCancellationRequested != true) _inflight = block;
                await HandleConnectionLostAsync().ConfigureAwait(false);
                return;
            }
        }
    }

    private byte[]? TakeAudio(bool finishing)
    {
        lock (_gate)
        {
            if (_audio.TryDequeue(out var packet)) return packet;
            // WASAPI 静音时可能不再回调。空闲一拍或用户暂停/结束就原样送尾包，不补静音、不多记时长。
            if (_filled == 0 || (!finishing && _time.GetElapsedTime(_lastInput) < PacketDuration)) return null;
            var tail = _partial[.._filled];
            _filled = 0;
            return tail;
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
        _charsBase = SessionBillableChars;
        _sentenceIdOffset = null;
        LiveMonitor?.Reset(_maxSentenceId, reconnecting: true);
        _state = SpeechCoordinatorState.Connecting;
        if (_options.Mode == SpeechMode.Live) LiveResumeChanged?.Invoke(null);
        _ready = CreateReadySource();
        // 预检和握手与首连共用同一条失败路径，避免发送泵停在 Connecting 且不再上报错误。
        await ConnectAndStartAsync(_ending.Token).ConfigureAwait(false);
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
