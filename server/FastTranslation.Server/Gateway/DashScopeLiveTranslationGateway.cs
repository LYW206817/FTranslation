using System.Diagnostics;
using System.Net.WebSockets;
using System.Text.Json;
using FastTranslation.Core.Speech;
using FastTranslation.Server.Storage;

namespace FastTranslation.Server.Gateway;

/// <summary>一轮双语同传。上游只能收到网关生成的固定配置、PCM 和结束信号。</summary>
internal sealed partial class DashScopeLiveTranslationGateway(SpeechOptions options, ILiveTranslationConnector connector,
    Uri endpoint, string apiKey, LocalSpeechTrace? trace = null)
{
    private static readonly TimeSpan SetupTimeout = TimeSpan.FromSeconds(9);
    // 切换只等配置确认。用户点结束时立即放弃未就绪的连接，收尾仍有原来的 3 秒。
    private static readonly TimeSpan SwitchTimeout = TimeSpan.FromMilliseconds(2500);
    // 强伴奏容易掩盖人声短停顿。只调百炼的检测阈值，仍由它按自然停顿断句，不切音频或重发。
    private const double VoiceDetectionThreshold = 0.6;
    private const int SilenceDurationMs = 200;
    private const int MaxBufferedBytes = 3 * 16000 * 2;
    private const int MaxBufferedPackets = 96;
    private static readonly TimeSpan FinishTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan NotifyTimeout = TimeSpan.FromSeconds(1);
    private readonly byte[] _input = new byte[64 * 1024];
    private readonly LiveSwitchPolicy _switch = new(trace?.Trial == SpeechTrial.MusicRecovery);
    private PreparedConnection? _preparation;
    private Task _retiring = Task.CompletedTask;
    private ModelLink? _current;
    private ModelLink? _tail;
    private bool _lostTail;
    private ModelLink Current => _current ?? throw new InvalidOperationException("Missing live connection.");
    private bool _notifyResume;
    private string _targetLanguage = LiveTargetCodes.Default;
    private Task<Frame>? _clientRead;

    internal async Task RelayAsync(WebSocket client, Guid userId, Guid deviceId, AccountStore store,
        ServerDatabase database, int sessionSeconds, Guid quotaId, string speechSource, int rate, Action releaseSession, CancellationToken ct)
    {
        var usage = new LiveTranslationUsage(options, sessionSeconds, store, database, userId, deviceId, quotaId, speechSource, rate);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        lifetime.CancelAfter(SetupTimeout);
        var finished = false;
        var limit = false;
        try
        {
            _targetLanguage = ReadTarget(await ReceiveAsync(client, _input, lifetime.Token).ConfigureAwait(false));
            _current = await OpenAsync(usage, 0, lifetime.Token, lifetime.Token).ConfigureAwait(false);
            await SendAsync(client, new { type = "ready", targetLanguage = _targetLanguage, charsPerSecond = rate }, lifetime.Token).ConfigureAwait(false);
            trace?.Mark(new(SpeechPoint.Ready));
            var duration = TimeSpan.FromSeconds(sessionSeconds);
            lifetime.CancelAfter(duration + FinishTimeout);
            limit = await StreamAsync(client, usage, duration, lifetime).ConfigureAwait(false);
            finished = !_lostTail;
        }
        catch (Exception ex) when (IsTransportFault(ex))
        {
            // 上游的报错可能含内部标识和原文。下行只给固定错误，绝不透传内容。
            trace?.Mark(new(ex is WebSocketException ? SpeechPoint.Lost : SpeechPoint.Error));
        }
        finally
        {
            try
            {
                var seconds = await SettleAsync(usage).ConfigureAwait(false);
                releaseSession();
                if (!ct.IsCancellationRequested && client.State == WebSocketState.Open)
                    await NotifyEndAsync(client, finished, limit, seconds).ConfigureAwait(false);
            }
            finally
            {
                // 收尾消息发完才能取消客户端读取；提前取消可能同时中止同一 WebSocket 上的发送。
                await lifetime.CancelAsync().ConfigureAwait(false);
                RetirePreparation();
                await ObserveReadAsync(_clientRead).ConfigureAwait(false);
                if (_current is not null) await _current.DisposeAsync().ConfigureAwait(false);
                if (_tail is not null) await _tail.DisposeAsync().ConfigureAwait(false);
                await _retiring.ConfigureAwait(false);
                trace?.Mark(new(finished ? SpeechPoint.Finished : SpeechPoint.Error));
            }
        }
    }

    private async Task<int?> SettleAsync(LiveTranslationUsage usage)
    {
        var seconds = _current is null ? null : await _current.SettlePendingAsync(usage).ConfigureAwait(false);
        if (_tail is not null) seconds = await _tail.SettlePendingAsync(usage).ConfigureAwait(false) ?? seconds;
        return usage.Complete() ?? seconds;
    }

    private string ReadTarget(Frame start)
    {
        var frame = start.Json();
        if (frame.String("type") != "start" || frame.Number("sampleRate") != 16000)
            throw new InvalidDataException("Expected a 16 kHz start frame.");
        _notifyResume = frame.Field("notifyResume").ValueKind == JsonValueKind.True;
        // v226：只有旧客户端缺字段才沿用中文。显式错误不可静默改译，也不能为它打开计费连接。
        if (!frame.TryGetProperty("targetLanguage", out _)) return LiveTargetCodes.Default;
        var target = frame.String("targetLanguage");
        if (!LiveTargetCodes.IsSupported(target)) throw new InvalidDataException("Unsupported live target language.");
        return target;
    }

    private async Task ConfigureAsync(WebSocket model, byte[] output, CancellationToken ct)
    {
        var threshold = trace?.Trial == SpeechTrial.LowerVad ? 0.4 : VoiceDetectionThreshold;
        trace?.Mark(new(SpeechPoint.Setup, Vad: (int)Math.Round(threshold * 1000), SilenceMs: SilenceDurationMs));
        // 见语音设计 §6.0。默认输出包含译音，仅在确认纯文本模式后才允许客户端开始上传。
        await SendAsync(model, new
        {
            type = "session.update",
            session = new
            {
                input_modalities = new[] { "audio" },
                output_modalities = new[] { "text" },
                // v225：字幕不区分说话人。默认的说话人分离会推迟首段，改用流式语音活动检测（语音设计 §6.0）。
                audio = new
                {
                    input = new
                    {
                        format = new { type = "pcm", sample_rate = 16000 },
                        turn_detection = new
                        {
                            type = "server_vad",
                            threshold,
                            silence_duration_ms = SilenceDurationMs
                        }
                    }
                },
                translation = new { language = _targetLanguage }
            }
        }, ct).ConfigureAwait(false);
        while (true)
        {
            var frame = (await ReceiveAsync(model, output, ct).ConfigureAwait(false)).Json();
            if (frame.String("type") == "session.created") continue;
            if (frame.String("type") != "session.updated")
                throw new InvalidDataException("Expected a session update.");
            CheckSession(frame.Field("session"));
            if (trace is not null) TraceConfiguration(frame.Field("session"));
            return;
        }
    }

    private void CheckSession(JsonElement session)
    {
        var modes = session.Field("output_modalities");
        if (modes.ValueKind != JsonValueKind.Array || modes.GetArrayLength() != 1
            || modes[0].ValueKind != JsonValueKind.String || modes[0].GetString() != "text"
            || !string.Equals(session.Field("translation").String("language"), _targetLanguage, StringComparison.Ordinal))
            throw new InvalidDataException("Expected text-only translation in the requested language.");
    }

    private async Task<ModelLink> OpenAsync(LiveTranslationUsage usage, int offset, CancellationToken lifetime,
        CancellationToken setup)
    {
        var socket = await ConnectModelAsync(setup).ConfigureAwait(false);
        try
        {
            var output = new byte[128 * 1024];
            await ConfigureAsync(socket, output, setup).ConfigureAwait(false);
            setup.ThrowIfCancellationRequested();
            return new ModelLink(socket, output, lifetime, offset, usage.BeginSegment());
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private async Task<bool> StreamAsync(WebSocket client, LiveTranslationUsage usage,
        TimeSpan duration, CancellationTokenSource lifetime)
    {
        var ct = lifetime.Token;
        var deadline = Task.Delay(duration, ct);
        while (!deadline.IsCompleted && usage.AvailableBytes > 0)
        {
            // 每侧至多一条在途读取。新字幕先处理，旧连接只收尾，所有客户端写入和记账仍在同一个循环中。
            _clientRead ??= ReceiveAsync(client, _input, ct);
            if (_tail is { } last)
                await Task.WhenAny(Current.Read, last.Read, _clientRead, deadline).ConfigureAwait(false);
            else
                await Task.WhenAny(Current.Read, _clientRead, deadline).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            await ReadIfReadyAsync(client, usage, ct).ConfigureAwait(false);
            if (_tail?.Read.IsCompleted == true) await ReadTailAsync(client, usage, ct).ConfigureAwait(false);
            if (!_clientRead.IsCompleted) continue;
            var frame = await _clientRead.ConfigureAwait(false);
            _clientRead = null;
            var bytes = AcceptedBytes(frame, usage.AvailableBytes);
            if (bytes == 0) break;
            trace?.Audio(SpeechPoint.Received, _input.AsSpan(0, bytes));
            await RouteAudioAsync(client, usage, bytes, deadline, ct).ConfigureAwait(false);
        }

        var limit = deadline.IsCompleted || usage.AvailableBytes == 0;
        trace?.Mark(new(SpeechPoint.Stop));
        lifetime.CancelAfter(FinishTimeout);
        Current.Finish();
        RetirePreparation();
        while (!Current.Meter.IsConfirmed)
        {
            if (_tail is { } last)
            {
                await Task.WhenAny(Current.Read, last.Read).ConfigureAwait(false);
                if (last.Read.IsCompleted) await ReadTailAsync(client, usage, ct).ConfigureAwait(false);
                if (!Current.Read.IsCompleted) continue;
            }
            await ReadModelAsync(Current, client, usage, ct).ConfigureAwait(false);
        }
        while (_tail is not null) await ReadTailAsync(client, usage, ct).ConfigureAwait(false);
        return limit;
    }

    private async Task RouteAudioAsync(WebSocket client, LiveTranslationUsage usage, int bytes,
        Task deadline, CancellationToken ct)
    {
        var audio = Current.Breaks;
        audio.Observe(_input.AsSpan(0, bytes));
        var speaking = Current.Captions.ActiveSpeechNumber is not null;
        var music = Current.Focus.HasRecentMusic;
        if (trace is not null) TraceMusicGuard(audio, speaking, music);
        if (_tail is null && _switch.ShouldSwitch(audio, speaking, music))
        {
            trace?.Mark(new(SpeechPoint.AttemptSwitch, Link: Current.Offset, PcmMs: audio.ElapsedMs,
                Music: music, Speaking: speaking, Cut: audio.HasCut));
            await SwitchAndForwardAsync(client, usage, bytes, deadline, ct).ConfigureAwait(false);
            return;
        }

        // 预备期仍把所有音频送给原连接。只有确认切换后才暂存，原连接在此之前继续识别。
        var prepare = _tail is null && _retiring.IsCompletedSuccessfully &&
            _switch.ShouldPrepare(audio, speaking, _preparation is not null, music);
        if (prepare && _preparation is null) _preparation = new PreparedConnection(connector, endpoint, apiKey);
        else if (prepare && _switch.CanPrepareWhileSpeaking) prepare = _preparation!.KeepWarm();
        await ForwardAsync(usage, _input.AsMemory(0, bytes), ct).ConfigureAwait(false);
        if (!prepare) RetirePreparation();
    }

    private async Task<WebSocket> ConnectModelAsync(CancellationToken ct)
    {
        if (_preparation is { } ready)
        {
            try
            {
                if (await ready.ActivateAsync(ct).ConfigureAwait(false) is { } socket) return socket;
            }
            // 停发期间也可能已到期。不能让隐式的异步释放越过本次交接的取消或截止时间。
            finally { RetirePreparation(); }
        }
        // 若短暂停顿后紧接真实换片，只在限时交接内等旧预备连接回收，不能同时开第三条。
        await _retiring.WaitAsync(ct).ConfigureAwait(false);
        var started = Stopwatch.GetTimestamp();
        var connected = await connector.ConnectAsync(endpoint, apiKey, null, ct).ConfigureAwait(false);
        if (_current is null) _switch.ObserveColdConnect(Stopwatch.GetElapsedTime(started));
        return connected;
    }

    private void RetirePreparation()
    {
        if (_preparation is not { } unused) return;
        _preparation = null;
        // DNS/TLS 的取消可能晚于下一包。原链继续转发，回收期间不再预备，退出时统一等完。
        _retiring = unused.DisposeAsync().AsTask();
    }

    private async Task ReadIfReadyAsync(WebSocket client, LiveTranslationUsage usage, CancellationToken ct)
    {
        if (Current.Read.IsCompleted) await ReadModelAsync(Current, client, usage, ct).ConfigureAwait(false);
    }

    private static int AcceptedBytes(Frame frame, long available)
    {
        if (frame.Type == WebSocketMessageType.Text && frame.Json().String("type") == "stop") return 0;
        if (frame.Type != WebSocketMessageType.Binary || frame.Data.Length == 0 || frame.Data.Length % 2 != 0)
            throw new InvalidDataException("Expected a PCM16 block.");
        return (int)Math.Min(frame.Data.Length, available);
    }

    private async Task ForwardAsync(LiveTranslationUsage usage, Memory<byte> audio, CancellationToken ct)
    {
        var link = Current;
        var inputRms = trace is null ? 0 : LocalSpeechTrace.Level(audio.Span);
        var bypass = trace?.Trial == SpeechTrial.NoFilter;
        link.Focus.Process(audio.Span, link.Captions.ActiveSpeechNumber, bypass);
        await SendAsync(link.Socket, new { type = "input_audio_buffer.append", audio }, ct).ConfigureAwait(false);
        usage.Sent(link.Meter, audio.Length);
        trace?.Mark(new(SpeechPoint.Forwarded, Link: link.Offset, PcmMs: link.Breaks.ElapsedMs, Bytes: audio.Length,
            Rms: LocalSpeechTrace.Level(audio.Span), InputRms: inputRms, Music: link.Focus.HasRecentMusic,
            Filtering: !bypass && link.Focus.IsFiltering, Speaking: link.Captions.ActiveSpeechNumber is not null,
            Signal: link.Breaks.HasSignal, Cut: link.Breaks.HasCut));
    }

    private async Task SwitchAndForwardAsync(WebSocket client, LiveTranslationUsage usage, int bytes,
        Task sessionLimit, CancellationToken ct)
    {
        // 只有握手中的一小段需要另存，正常音频直接使用接收缓冲区。任何时刻只有一个发送目的地。
        var pending = new List<byte[]> { _input[..bytes] };
        using var setup = CancellationTokenSource.CreateLinkedTokenSource(ct);
        setup.CancelAfter(SwitchTimeout);
        var started = Stopwatch.GetTimestamp();
        var opening = TryOpenAsync(usage, ct, setup.Token);
        var keep = false;
        try
        {
            keep = await BufferUntilReadyAsync(client, usage, pending, opening, sessionLimit, ct).ConfigureAwait(false);
        }
        finally
        {
            if (!keep)
            {
                await setup.CancelAsync().ConfigureAwait(false);
                if (await opening.ConfigureAwait(false) is { } unused) await unused.DisposeAsync().ConfigureAwait(false);
            }
        }
        var next = keep ? await opening.ConfigureAwait(false) : null;
        trace?.Mark(new(next is null ? SpeechPoint.Kept : SpeechPoint.Switched, Link: next?.Offset ?? Current.Offset,
            DurationMs: (int)Stopwatch.GetElapsedTime(started).TotalMilliseconds));
        if (next is not null) await ActivateAsync(client, next, started, ct).ConfigureAwait(false);
        else if (Current.HasFailed) throw new InvalidDataException("No available live connection.");
        for (var i = 0; i < pending.Count; i++)
        {
            // 触发判断时旧连接已经观察过首包。握手失败时不能重复推进其 PCM 时钟。
            if (next is not null || i > 0) Current.Breaks.Observe(pending[i]);
            await ForwardAsync(usage, pending[i], ct).ConfigureAwait(false);
        }
    }

    private async Task ActivateAsync(WebSocket client, ModelLink next, long started, CancellationToken ct)
    {
        var previous = Current;
        _current = next;
        _switch.Switched();
        next.Focus.ContinueAudio(previous.Focus);
        if (previous.HasFailed) await previous.DisposeAsync().ConfigureAwait(false);
        else
        {
            _tail = previous;
            previous.Finish();
        }
        if (_notifyResume)
        {
            // 只在上游就绪后通知。让浮窗从切口起算阅读时间，失败回退时不能误撤旧字幕。
            var switchWaitMs = (int)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            await SendAsync(client, new { type = "speechResumed", id = next.ClientId(1), switchWaitMs, startsNewStream = true }, ct)
                .ConfigureAwait(false);
        }
    }

    private async Task<ModelLink?> TryOpenAsync(LiveTranslationUsage usage, CancellationToken lifetime,
        CancellationToken setup)
    {
        try
        {
            return await OpenAsync(usage, Current.NextOffset, lifetime, setup).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsTransportFault(ex))
        {
            // 未获确认的候选还没接触过音频，原连接可安全接下全部待发包。
            return null;
        }
    }

    private async Task<bool> BufferUntilReadyAsync(WebSocket client, LiveTranslationUsage usage,
        List<byte[]> pending, Task opening, Task sessionLimit, CancellationToken ct)
    {
        var buffered = pending[0].Length;
        var forStall = _switch.HasRetriedStall;
        while (!opening.IsCompleted)
        {
            if (pending.Count >= MaxBufferedPackets || buffered >= usage.AvailableBytes) return false;
            _clientRead ??= ReceiveAsync(client, _input, ct);
            var previous = Current.Read;
            await Task.WhenAny(opening, previous, _clientRead, sessionLimit).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (sessionLimit.IsCompleted) return false;
            if (previous.IsCompleted && await ReadPreviousAsync(Current, client, usage, ct).ConfigureAwait(false))
                return true;
            // 硬切口仍要隔离前文。只有因停滞而开候选时，旧连接恢复出字才取消接替。
            if (forStall && !_switch.HasRetriedStall) return false;
            if (!_clientRead.IsCompleted) continue;
            var bytes = AcceptedBytes(await _clientRead.ConfigureAwait(false), usage.AvailableBytes - buffered);
            // stop 或超出缓冲上限的一包留在 _clientRead，交给主循环按原顺序处理。
            if (bytes == 0 || buffered + bytes > MaxBufferedBytes) return false;
            trace?.Audio(SpeechPoint.Received, _input.AsSpan(0, bytes));
            pending.Add(_input[..bytes]);
            buffered += bytes;
            _clientRead = null;
        }
        return true;
    }

    private async Task ReadTailAsync(WebSocket client, LiveTranslationUsage usage, CancellationToken ct)
    {
        var last = _tail!;
        if (!await ReadPreviousAsync(last, client, usage, ct).ConfigureAwait(false)) return;
        _tail = null;
        await last.DisposeAsync().ConfigureAwait(false);
    }

    private async Task<bool> ReadPreviousAsync(ModelLink previous, WebSocket client, LiveTranslationUsage usage,
        CancellationToken ct)
    {
        var read = previous.Read;
        try
        {
            return await ReadModelAsync(previous, client, usage, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && client.State == WebSocketState.Open &&
            (ex is InvalidDataException or JsonException || !read.IsCompletedSuccessfully && IsTransportFault(ex)))
        {
            // 只隔离旧链的读取或协议异常，客户端写入和数据库失败仍须中断。
            previous.HasFailed = true;
            _lostTail = true;
            return true;
        }
    }

    private static Task NotifyResumeAsync(WebSocket client, int id, CancellationToken ct) =>
        SendAsync(client, new { type = "speechResumed", id }, ct);

    private static bool IsTransportFault(Exception ex) => ex is WebSocketException or IOException or JsonException
        or InvalidDataException or OperationCanceledException or HttpRequestException or TimeoutException;

    private async Task<bool> ReadModelAsync(ModelLink link, WebSocket client, LiveTranslationUsage usage, CancellationToken ct)
    {
        var frame = await link.TakeAsync().ConfigureAwait(false);
        if (link == Current) _switch.ModelEvent(link.Breaks);
        var type = frame.String("type");
        if (trace is not null) TraceModel(link, frame, type);
        if (type == "session.finished")
        {
            await link.ConfirmAsync().ConfigureAwait(false);
            return true;
        }
        if (type == "session.updated") CheckSession(frame.Field("session"));
        if (type is "" or "error" or "conversation.item.input_audio_transcription.failed"
            || type.StartsWith("response.audio", StringComparison.Ordinal))
            throw new InvalidDataException("Unexpected translation response.");

        var response = frame.Field("response");
        if (response.Field("modalities").Items().Any(mode => mode.ValueKind == JsonValueKind.String && mode.GetString() == "audio")
            || frame.Field("part").String("type") == "audio")
            throw new InvalidDataException("Unexpected audio modality.");
        if (type == "response.done")
        {
            var priorAudio = link.Meter.Audio ?? 0;
            var priorText = link.Meter.Text;
            if (usage.Observe(link.Meter, response.Field("usage")) is { } seconds)
                await SendAsync(client, new { type = "usage", seconds }, ct).ConfigureAwait(false);
            trace?.Mark(new(SpeechPoint.Usage, Link: link.Offset, AudioTokens: link.Meter.Audio - priorAudio,
                TextTokens: link.Meter.Text - priorText));
            if (response.String("status") is not ("" or "completed")
                || response.Field("output").Items().Any(item => item.Field("content").Items().Any(c => c.String("type") == "audio")))
                throw new InvalidDataException("Translation was not completed as text.");
            if (link == Current && link.Meter.Audio > priorAudio && link.Meter.Text == priorText)
                _switch.AudioWithoutTranslation(link.Breaks);
        }
        await SendCaptionsAsync(link, client, frame, ct).ConfigureAwait(false);
        return false;
    }

    private async Task SendCaptionsAsync(ModelLink link, WebSocket client, JsonElement frame, CancellationToken ct)
    {
        var captions = link.Captions;
        var previousEmptyEnd = captions.EmptyTurnEndMs;
        var previousSpeech = captions.LatestSpeechNumber;
        foreach (var line in captions.Apply(frame, link.Focus.QuietStartMs, link.Breaks))
        {
            // 旧上游可补完自己的句子，但不得重置新上游的停滞计时或让新视频承接旧句。
            if (captions.IsLatestProgress(line))
            {
                link.Focus.CaptionArrived();
                if (link == Current) _switch.Progress(link.Breaks, line.HasTranslationProgress);
            }
            link.Meter.HasCaption = true;
            await SendAsync(client, new
            {
                type = "caption", id = link.ClientId(line.Id), text = line.Text, target = line.Target, final = line.Final,
                sourceStart = line.SourceStart, targetStart = line.TargetStart,
                // 新连接的单侧首稿立即接替。双语到齐后已和旧上下文隔离，不再按旧尾片限时退场。
                afterGap = link.StartsReplacement(line) || line.IsAfterGap
            }, ct).ConfigureAwait(false);
            trace?.Text(SpeechPoint.CaptionOut, line.Text, line.Target, link.ClientId(line.Id), line.Final, link.Offset);
        }
        if (captions.EmptyTurnEndMs is int end && end != previousEmptyEnd)
        {
            trace?.Mark(new(SpeechPoint.EmptyTurn, Link: link.Offset, PcmMs: end));
            link.Focus.EmptyTurnEnded(end);
        }
        if (link != Current || captions.LatestSpeechNumber <= previousSpeech) return;
        var start = frame.Number("audio_start_ms");
        _switch.SpeechStarted(link.Breaks, previousEmptyEnd, start);
        if (_notifyResume && link.Breaks.TryNotify(start))
            await NotifyResumeAsync(client, link.ClientId(captions.LatestSpeechNumber), ct).ConfigureAwait(false);
    }

    private static async Task NotifyEndAsync(WebSocket client, bool finished, bool limit, int? seconds)
    {
        using var timeout = new CancellationTokenSource(NotifyTimeout);
        try
        {
            if (seconds is not null)
                await SendAsync(client, new { type = "usage", seconds }, timeout.Token).ConfigureAwait(false);
            if (finished && !limit)
                await SendAsync(client, new { type = "finished" }, timeout.Token).ConfigureAwait(false);
            else if (limit)
                await SendAsync(client, new { type = "error", code = "session_limit", message = "本轮语音时长已用完。" }, timeout.Token)
                    .ConfigureAwait(false);
            else
                await SendAsync(client, new { type = "error", code = "live_failed", message = "实时同传连接中断，请重新开始。" }, timeout.Token)
                    .ConfigureAwait(false);
            await client.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or IOException)
        {
            // 对端也可能已经关闭窗口，不再重发结束通知。
        }
    }

    private static async Task ObserveReadAsync(Task<Frame>? read)
    {
        if (read is null) return;
        try { await read.ConfigureAwait(false); }
        catch (Exception ex) when (IsTransportFault(ex) || ex is ObjectDisposedException)
        {
            // 收尾后只回收未使用的并行读取，不允许再更新字幕或记账。
        }
    }

    private static Task SendAsync(WebSocket socket, object payload, CancellationToken ct) =>
        socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(payload), WebSocketMessageType.Text, true, ct);

    private static async Task<Frame> ReceiveAsync(WebSocket socket, byte[] buffer, CancellationToken ct)
    {
        var used = 0;
        while (true)
        {
            var result = await socket.ReceiveAsync(buffer.AsMemory(used), ct).ConfigureAwait(false);
            if (result.MessageType == WebSocketMessageType.Close)
                throw new WebSocketException(WebSocketError.ConnectionClosedPrematurely);
            used += result.Count;
            if (result.EndOfMessage) return new Frame(result.MessageType, buffer.AsMemory(0, used));
            if (used == buffer.Length) throw new InvalidDataException("Oversized WebSocket message.");
        }
    }

    private readonly record struct Frame(WebSocketMessageType Type, ReadOnlyMemory<byte> Data)
    {
        internal JsonElement Json() => Type == WebSocketMessageType.Text
            ? JsonSerializer.Deserialize<JsonElement>(Data.Span)
            : throw new InvalidDataException("Expected a text frame.");
    }
}
