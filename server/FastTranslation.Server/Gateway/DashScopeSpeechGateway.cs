using System.Globalization;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using FastTranslation.Server.Domain;
using FastTranslation.Server.Storage;

namespace FastTranslation.Server.Gateway;

/// <summary>识别和标准翻译会话的记账结果。Recorded 表示本次扣除了字符额度，不表示上游是否报告过用量。</summary>
public sealed record SpeechRelayResult(bool Recorded, long QuotaChars, long CostMicros, double? DurationSeconds);

/// <summary>
/// 兼容识别和标准翻译共用 ASR 中继。DashScope 的 run-task 协议全部留在这里,
/// 以后换讯飞/腾讯只改这一个类。上游用量只出现在 result-generated 帧上(会话累计,
/// task-finished 帧没有——POC 实证),所以客户端半路断掉也要把见过的用量记账。
/// </summary>
public sealed class DashScopeSpeechGateway
{
    /// <summary>DashScope 一帧 result-generated 里报的用量(会话累计)。</summary>
    private readonly record struct AsrUsage(int DurationSeconds, long InputTokens, long OutputTokens);
    private const int SampleRate = 16_000;
    private const int BytesPerSecond = SampleRate * sizeof(short);
    private const int FrameBufferBytes = 64 * 1024;
    private static readonly TimeSpan FinishGrace = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan PumpGrace = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan ClientShutdownGrace = TimeSpan.FromSeconds(2);

    private readonly SpeechOptions _options;
    private readonly Func<CancellationToken, Task<WebSocket>> _connectUpstream;

    public DashScopeSpeechGateway(SpeechOptions options, string apiKey,
        Func<CancellationToken, Task<WebSocket>>? connectUpstream = null)
    {
        _options = options;
        _connectUpstream = connectUpstream ?? (ct => new StandardSpeechConnector().ConnectAsync(options, apiKey, ct));
    }

    /// <summary>转发旧版识别会话，并在上游收尾后结算已观察到的累计用量。</summary>
    /// <param name="sessionSeconds">本次会话允许的最长秒数（已按剩余额度截断，见 SpeechQuota）。</param>
    public Task<SpeechRelayResult> RelayAsync(WebSocket client, Guid userId, Guid deviceId,
        AccountStore store, ServerDatabase database, int sessionSeconds, Guid? quotaId, string speechSource,
        CancellationToken requestAborted) =>
        RelayAsync(client, userId, deviceId, store, database, sessionSeconds, quotaId, speechSource, null, null, requestAborted);

    internal async Task<SpeechRelayResult> RelayAsync(WebSocket client, Guid userId, Guid deviceId,
        AccountStore store, ServerDatabase database, int sessionSeconds, Guid? quotaId, string speechSource,
        StandardSpeechTranslation? standard, Action? releaseSession, CancellationToken requestAborted)
    {
        // 硬顶从进入中继开始计算，不能因等待 start 或上游握手而延长可用时长。
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        using var tailBudget = standard is null ? null : new CancellationTokenSource();
        if (standard is not null) standard.StopDeadline = tailBudget!.Token;
        timeout.CancelAfter(TimeSpan.FromSeconds(sessionSeconds));
        var usage = new SessionUsage(_options, store, database, userId, deviceId, quotaId, speechSource,
            sessionSeconds, standard is not null);
        // 取消 WebSocket 的在途读可能连发送方向一起中止。先单独停上游，客户端保留到结算和关流。
        using var pumpStop = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        var recognition = new RecognitionTask(this, standard, usage, pumpStop.Token);
        SpeechRelayResult result;
        try
        {
            await recognition.ForwardAsync(client, timeout.Token).ConfigureAwait(false);
        }
        catch (WebSocketException)
        {
            // 客户端断开也可能同时取消请求；不能用取消状态过滤，否则正常断连会漏成 500。
            standard?.SpeechTrace?.Mark(new(SpeechPoint.Lost));
        }
        catch (OperationCanceledException)
        {
            // v81：只有会话硬顶到期才提示用户；区分主动关闭和讲满额度。
            if (timeout.IsCancellationRequested && !requestAborted.IsCancellationRequested)
            {
                await TrySendErrorAsync(client, "session_timeout",
                    "本次语音已达时长上限（按剩余额度计算），请稍后重新开始").ConfigureAwait(false);
            }
        }
        finally
        {
            // 上游最后一条 usage 可能晚于 stop，且关流不能抢在超时提示之前。
            var confirmed = await recognition.FinishAsync(tailBudget).ConfigureAwait(false);
            // 限时收尾失败时，仍在等待的句级翻译必须停在本连接，不能再写下一轮字幕。
            if (!confirmed) pumpStop.Cancel();
            result = usage.Complete();
            if (standard is not null)
            {
                // v257：finished 是“尾句已确认、可以重开”的承诺，不用连接关闭代替它。
                standard.SpeechTrace?.Mark(new(confirmed ? SpeechPoint.Finished : SpeechPoint.Error));
                releaseSession?.Invoke();
                await SendSettlementAsync(client, result.QuotaChars / _options.QuotaCharsPerSecond, confirmed,
                    recognition.LimitReached, recognition.Failed)
                    .ConfigureAwait(false);
            }
            await CloseClientAsync(client, recognition.PendingRead).ConfigureAwait(false);
        }
        return result;
    }

    private static async Task SendSettlementAsync(WebSocket client, long seconds, bool confirmed, bool limitReached, bool failed)
    {
        if (client.State != WebSocketState.Open) return;
        try
        {
            using var grace = new CancellationTokenSource(ClientShutdownGrace);
            if (seconds > 0)
                await SendTextAsync(client, JsonSerializer.Serialize(new { type = "usage", seconds }), grace.Token)
                    .ConfigureAwait(false);
            // 播放中达到上限不是用户点了结束；显式告知，避免客户端把正常收口当成断网重连。
            if (limitReached)
                await TrySendErrorAsync(client, "session_limit", "本次语音已达时长上限，请重新开始。").ConfigureAwait(false);
            else if (failed)
                await TrySendErrorAsync(client, "recognition_failed", "标准翻译识别中断，请重新开始。").ConfigureAwait(false);
            else if (confirmed)
                await SendTextAsync(client, """{"type":"finished"}""", grace.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is WebSocketException or IOException or OperationCanceledException)
        {
            // 账本已提交；掉线后不能因为无法送达回执再扣一次。
        }
    }

    private sealed class RecognitionTask(DashScopeSpeechGateway gateway, StandardSpeechTranslation? standard,
        SessionUsage usage, CancellationToken pumpToken)
    {
        private readonly byte[] _buffer = new byte[FrameBufferBytes];
        private WebSocket? _upstream;
        private Task<bool>? _pump;
        private string _taskId = string.Empty;
        private bool _finishSent;

        private readonly TaskCompletionSource _upstreamEnded = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task<WebSocketReceiveResult>? PendingRead { get; private set; }
        internal bool LimitReached { get; private set; }
        internal bool Failed { get; private set; }

        private void SignalEnd(bool taskFailed)
        {
            if (taskFailed) Failed = true;
            _upstreamEnded.TrySetResult();
        }

        internal async Task ForwardAsync(WebSocket client, CancellationToken ct)
        {
            using var writes = CancellationTokenSource.CreateLinkedTokenSource(ct);
            while (client.State == WebSocketState.Open && !ct.IsCancellationRequested)
            {
                var received = await ReadClientAsync(client, ct).ConfigureAwait(false);
                if (received is null || received.MessageType == WebSocketMessageType.Close) return;
                if (received.MessageType != WebSocketMessageType.Text)
                {
                    if (_upstream is null || received.Count == 0) continue;
                    // 墙钟只能限制连接时长。标准协议还要限制实际 PCM 长度，不能一次塞进超过预留的音频。
                    var count = (int)Math.Min(received.Count, usage.AvailableBytes);
                    standard?.SpeechTrace?.Audio(SpeechPoint.Received, _buffer.AsSpan(0, count));
                    var sending = _upstream.SendAsync(new ArraySegment<byte>(_buffer, 0, count),
                        WebSocketMessageType.Binary, received.EndOfMessage || count == usage.AvailableBytes, writes.Token);
                    await CompleteWriteAsync(sending, writes).ConfigureAwait(false);
                    standard?.SpeechTrace?.Audio(SpeechPoint.Forwarded, _buffer.AsSpan(0, count));
                    standard?.Pause.Observe(_buffer.AsSpan(0, count), usage.SentBytes);
                    usage.Sent(count);
                    if (usage.AvailableBytes == 0)
                    {
                        LimitReached = true;
                        await RequestFinishAsync(_upstream, writes).ConfigureAwait(false);
                        return;
                    }
                    continue;
                }

                var text = Encoding.UTF8.GetString(_buffer, 0, received.Count);
                if (_upstream is null && TryParseStart(text, out var sampleRate, out var language, out var target))
                {
                    if (standard is not null && (sampleRate != SampleRate || !standard.SelectTarget(target)))
                    {
                        await TrySendErrorAsync(client, "invalid_standard_setup", "标准翻译的目标语言或音频格式不受支持。")
                            .ConfigureAwait(false);
                        return;
                    }
                    _upstream = await gateway._connectUpstream(ct).ConfigureAwait(false);
                    await SendRunTaskAsync(_upstream, sampleRate, standard is null ? language : "auto", ct).ConfigureAwait(false);
                    _pump = PumpUpstreamAsync(client, _upstream, usage, standard, gateway._options.QuotaCharsPerSecond, SignalEnd, pumpToken);
                }
                else if (IsStop(text) && _upstream is not null)
                {
                    await RequestFinishAsync(_upstream, writes).ConfigureAwait(false);
                    return;
                }
            }
        }

        private async Task<WebSocketReceiveResult?> ReadClientAsync(WebSocket client, CancellationToken ct)
        {
            var reading = client.ReceiveAsync(new ArraySegment<byte>(_buffer), ct);
            if (_pump is null) return await reading.ConfigureAwait(false);
            if (!reading.IsCompleted)
                await Task.WhenAny(reading, _upstreamEnded.Task).ConfigureAwait(false);
            if (!_upstreamEnded.Task.IsCompleted || ct.IsCancellationRequested)
                return await reading.ConfigureAwait(false);

            // 非客户端 stop 引起的结束，即使模型回 task-finished 也不能承诺尾句完整。
            // 现有读留给关闭握手，不能再并发启动第二次 ReceiveAsync。
            PendingRead = reading;
            Failed = true;
            usage.StopProgress();
            return null;
        }

        // 读泵可能已收到上游结束帧，而音频或 finish 仍被套接字背压阻塞。
        // 只取消本连接上行，并观察该写入结束，保留下行的尾句和结算机会。
        private async Task CompleteWriteAsync(Task sending, CancellationTokenSource writes)
        {
            if (!sending.IsCompleted)
            {
                await Task.WhenAny(sending, _upstreamEnded.Task).ConfigureAwait(false);
                if (!sending.IsCompleted)
                {
                    if (!_finishSent) Failed = true;
                    usage.StopProgress();
                    await writes.CancelAsync().ConfigureAwait(false);
                }
            }
            await sending.ConfigureAwait(false);
        }

        private Task RequestFinishAsync(WebSocket upstream, CancellationTokenSource writes)
        {
            standard?.SpeechTrace?.Mark(new(SpeechPoint.Stop));
            // 发送中断时无法确定对端是否收到了 finish-task，不能在收尾时再发一次。
            _finishSent = true;
            usage.StopProgress();
            return CompleteWriteAsync(SendFinishTaskAsync(upstream, writes.Token), writes);
        }

        internal async Task<bool> FinishAsync(CancellationTokenSource? tailBudget)
        {
            if (_upstream is null) return false;
            if (!_finishSent && !_upstreamEnded.Task.IsCompleted)
            {
                try
                {
                    // 客户端未发 stop 就离开时，仍要给上游一次独立、限时的收尾机会。
                    using var grace = new CancellationTokenSource(FinishGrace);
                    await SendFinishTaskAsync(_upstream, grace.Token).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // 断线后无法补发，仍需结算已经收到的用量。
                }
            }
            try
            {
                // v262：点结束时可能还欠一次稳定短句和一次尾段补译。仅标准模式留出这一次等待，
                // 总时限仍短于客户端的收尾超时，旧识别通道不延长。
                var grace = standard is null ? PumpGrace : PumpGrace + StandardSpeechTranslation.TranslationTimeout;
                // 连续短答积压时，先停翻译请求，留出 200ms 写出已确认原文，不能误报尾句完整。
                tailBudget?.CancelAfter(grace - TimeSpan.FromMilliseconds(200));
                return _pump is not null && await _pump.WaitAsync(grace).ConfigureAwait(false)
                    && _finishSent && standard?.TailTruncated != true;
            }
            catch (Exception ex) when (ex is TimeoutException or WebSocketException or IOException
                or OperationCanceledException or JsonException or InvalidOperationException or FormatException)
            {
                // 超时也要结算，未收到上游确认则只保留已交付的字幕，不宣称尾句完整。
                return false;
            }
            finally
            {
                _upstream.Dispose();
            }
        }

        private Task SendRunTaskAsync(WebSocket upstream, int sampleRate, string language, CancellationToken ct)
        {
            _taskId = Guid.NewGuid().ToString("D");
            // 自动识别不带语种提示；显式语种来自客户端，必须转义以隔离上游参数。
            var hints = string.Equals(language, "auto", StringComparison.Ordinal)
                ? string.Empty
                : ",\"language_hints\":[" + JsonSerializer.Serialize(language) + "]";
            // 仅调整标准翻译的流式识别。保留旧识别端点及其他模型的默认参数。
            var silence = standard is not null && gateway._options.Model == "qwen-audio-3.1-asr-flash-streaming"
                ? ",\"max_sentence_silence\":200" : string.Empty;
            var frame = "{\"header\":{\"action\":\"run-task\",\"task_id\":\"" + _taskId
                + "\",\"streaming\":\"duplex\"},\"payload\":{\"task_group\":\"audio\",\"task\":\"asr\","
                + "\"function\":\"recognition\",\"model\":\"" + gateway._options.Model
                + "\",\"parameters\":{\"format\":\"pcm\",\"sample_rate\":"
                + sampleRate.ToString(CultureInfo.InvariantCulture) + hints + silence + "},\"input\":{}}}";
            return SendTextAsync(upstream, frame, ct);
        }

        private Task SendFinishTaskAsync(WebSocket upstream, CancellationToken ct) =>
            SendTextAsync(upstream, "{\"header\":{\"action\":\"finish-task\",\"task_id\":\"" + _taskId
                + "\",\"streaming\":\"duplex\"},\"payload\":{\"input\":{}}}", ct);
    }

    private sealed class SessionUsage(SpeechOptions options, AccountStore store, ServerDatabase database,
        Guid userId, Guid deviceId, Guid? quotaId, string speechSource, int sessionSeconds, bool isStandard)
    {
        private long _sentBytes;
        private bool _settled;
        private volatile bool _finishing;
        internal void StopProgress() => _finishing = true;
        internal long SentBytes => Interlocked.Read(ref _sentBytes);
        internal TimeSpan AudioSent => TimeSpan.FromSeconds((double)SentBytes / BytesPerSecond);
        internal long AvailableBytes => isStandard ? (long)sessionSeconds * BytesPerSecond - _sentBytes : long.MaxValue;
        internal void Sent(int bytes) => Interlocked.Add(ref _sentBytes, bytes);

        private readonly DateTimeOffset _startedAtUtc = DateTimeOffset.UtcNow;
        // v127：泵的限时等待结束后，迟到的用量与最低时长结算仍可能并发。
        // 同一把锁覆盖读累计值、写入增量和推进游标，避免重复扣费或丢增量。
        private readonly Lock _gate = new();
        private AsrUsage? _latest;
        private AsrUsage _billed;
        private long _billedChars;
        private long _billedCost;

        internal int? Observe(AsrUsage usage)
        {
            lock (_gate)
            {
                if (_settled) return null;
                _latest = usage;
                if (isStandard && Interlocked.Read(ref _sentBytes) == 0) return null;
                var previous = _billed.DurationSeconds;
                Bill(usage);
                // 收尾时仍结算迟到的用量，由最后一帧统一回执，不能每条尾句都刷一次余额。
                return !_finishing && _billed.DurationSeconds > previous ? _billed.DurationSeconds : null;
            }
        }

        internal SpeechRelayResult Complete()
        {
            lock (_gate)
            {
                _settled = true;
                // 兼容识别保留墙钟兜底。标准模式按已发送的 PCM 兜底，握手失败、空连接不产生保底扣款。
                if (isStandard && _sentBytes == 0) return new SpeechRelayResult(false, 0, 0, null);
                var fallback = isStandard ? (int)Math.Ceiling((double)_sentBytes / BytesPerSecond)
                    : Math.Min(Math.Max(0, (int)(DateTimeOffset.UtcNow - _startedAtUtc).TotalSeconds), sessionSeconds);
                var usage = _latest ?? new AsrUsage(fallback, 0, 0);
                Bill(usage with { DurationSeconds = Math.Max(usage.DurationSeconds, options.MinSeconds) });
                return new SpeechRelayResult(_billedChars > 0, _billedChars, _billedCost, usage.DurationSeconds);
            }
        }

        private void Bill(AsrUsage usage)
        {
            // 上游给出会话累计量，按增量实时入账；额度按秒折算字符，网关成本按 token 估算。
            var seconds = Math.Clamp(usage.DurationSeconds, _billed.DurationSeconds, sessionSeconds);
            var deltaSeconds = seconds - _billed.DurationSeconds;
            var deltaIn = Math.Max(0L, usage.InputTokens - _billed.InputTokens);
            var deltaOut = Math.Max(0L, usage.OutputTokens - _billed.OutputTokens);
            if (deltaSeconds == 0 && deltaIn == 0 && deltaOut == 0) return;

            var chars = (long)deltaSeconds * options.QuotaCharsPerSecond;
            var cost = Pricing.TextCostMicros(options.Model, deltaIn, deltaOut);
            if (!store.RecordUsage(userId, deviceId, (int)Math.Min(chars, int.MaxValue), options.Model,
                (int)Math.Min(deltaIn, int.MaxValue), (int)Math.Min(deltaOut, int.MaxValue),
                cost, database.NowUnix, source: speechSource, reservationId: quotaId, completeReservation: false))
                throw new InvalidOperationException("Speech reservation expired.");
            _billed = new AsrUsage(seconds, _billed.InputTokens + deltaIn, _billed.OutputTokens + deltaOut);
            _billedChars += chars;
            _billedCost += cost;
        }
    }

    private static async Task<WebSocketReceiveResult?> ReadUpstreamAsync(WebSocket client, WebSocket upstream,
        StandardSpeechTranslation? standard, byte[] buffer, CancellationToken ct)
    {
        var reading = ReadFrameAsync(upstream, buffer, standard is not null, ct);
        // 译文和识别帧只由下行循环写出。即使上游正停顿或分片未到齐，也能及时显示译文。
        while (standard?.Pending is { } pending && await Task.WhenAny(pending, reading).ConfigureAwait(false) == pending)
            await standard.CompleteReadyAsync(client, ct).ConfigureAwait(false);
        return await reading.ConfigureAwait(false);
    }

    private static async Task<WebSocketReceiveResult?> ReadFrameAsync(WebSocket upstream, byte[] buffer,
        bool standard, CancellationToken ct)
    {
        try
        {
            var frame = await upstream.ReceiveAsync(new ArraySegment<byte>(buffer), ct).ConfigureAwait(false);
            return frame.MessageType == WebSocketMessageType.Close ? null : frame;
        }
        catch (Exception ex) when (standard && ex is WebSocketException or IOException)
        {
            // 识别连接异常关闭与收到 Close 一样，只保全此前收到的完整终稿。
            return null;
        }
    }

    private static JsonDocument? ReadEvent(MemoryStream buffer, bool standard)
    {
        try { return JsonDocument.Parse(buffer.GetBuffer().AsMemory(0, (int)buffer.Length)); }
        catch (JsonException) when (standard) { return null; }
    }

    private static async Task<bool> PumpUpstreamAsync(WebSocket client, WebSocket upstream, SessionUsage usage,
        StandardSpeechTranslation? standard, int rate, Action<bool> signalEnd, CancellationToken ct)
    {
        var buffer = new byte[FrameBufferBytes];
        // v82：带 words 的长句终稿可能跨帧，必须等整条消息拼完再解析，否则会丢失终稿。
        using var textBuffer = new MemoryStream();
        try
        {
            while (upstream.State == WebSocketState.Open && !ct.IsCancellationRequested)
            {
                var received = await ReadUpstreamAsync(client, upstream, standard, buffer, ct).ConfigureAwait(false);
                if (received is null) break;
                if (received.MessageType != WebSocketMessageType.Text) continue;

                textBuffer.Write(buffer, 0, received.Count);
                while (!received.EndOfMessage)
                {
                    received = await ReadUpstreamAsync(client, upstream, standard, buffer, ct).ConfigureAwait(false);
                    if (received?.MessageType != WebSocketMessageType.Text) break;
                    textBuffer.Write(buffer, 0, received.Count);
                }
                if (received is null) break;

                using var json = ReadEvent(textBuffer, standard is not null);
                if (json is null) break;
                textBuffer.SetLength(0);
                var root = json.RootElement;
                if (root.Field("header").Field("event") is not { ValueKind: JsonValueKind.String } evt) continue;
                if (evt.GetString() is "task-finished" or "task-failed")
                {
                    signalEnd(evt.GetString() == "task-failed");
                    standard?.SpeechTrace?.Mark(new(evt.GetString() == "task-finished"
                        ? SpeechPoint.ModelFinished : SpeechPoint.ModelError));
                    if (standard is not null) await standard.FinishPendingAsync(client, ct).ConfigureAwait(false);
                    if (evt.GetString() == "task-finished") return true;
                }
                if (!await ForwardEventAsync(client, root, evt.GetString(), usage, standard, rate, ct).ConfigureAwait(false))
                    return false;
            }
            signalEnd(false);
            // 上游主动关闭不代表客户端离开。保全已确认的原文和尾译，仍不发送正常结束确认。
            if (standard is not null && client.State == WebSocketState.Open && !ct.IsCancellationRequested)
                await standard.FinishPendingAsync(client, ct).ConfigureAwait(false);
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            // 会话到期或请求中止，调用方统一收尾。
        }
        finally
        {
            signalEnd(false);
            if (standard is not null) await standard.CancelPendingAsync().ConfigureAwait(false);
        }
        return false;
    }

    private static async Task<bool> ForwardEventAsync(WebSocket client, JsonElement root, string? kind, SessionUsage usage,
        StandardSpeechTranslation? standard, int rate, CancellationToken ct)
    {
        switch (kind)
        {
            case "task-started":
                var ready = standard is null ? """{"type":"ready"}"""
                    : JsonSerializer.Serialize(new { type = "ready", targetLanguage = standard.Target, charsPerSecond = rate });
                await SendTextAsync(client, ready, ct).ConfigureAwait(false);
                standard?.SpeechTrace?.Mark(new(SpeechPoint.Ready));
                break;
            case "result-generated":
                if (standard is not null)
                {
                    // 翻译或下行可能超时；先记录上游用量，进度回执发累计秒数而非增量。
                    var progress = TryReadUsage(root, out var observed) ? usage.Observe(observed) : null;
                    if (TryReadSentence(root, out var id, out var text, out var done))
                    {
                        standard.SpeechTrace?.Text(done ? SpeechPoint.SourceDone : SpeechPoint.SourceDelta, text, null, id, done);
                        var pausedWord = done ? 0 : standard.Pause.WordEnd(text, root.Field("payload").Field("output").Field("sentence"));
                        await standard.SendCaptionAsync(client, id, text, done, usage.AudioSent, pausedWord, ct).ConfigureAwait(false);
                    }
                    if (progress is { } seconds)
                        await standard.ReportProgressAsync(client, seconds, ct).ConfigureAwait(false);
                    break;
                }
                if (TryReadSentence(root, out var sentenceId, out var sentenceText, out var final))
                {
                    var frame = "{\"type\":\"sentence\",\"id\":" + sentenceId.ToString(CultureInfo.InvariantCulture)
                        + ",\"text\":" + JsonSerializer.Serialize(sentenceText)
                        + ",\"final\":" + (final ? "true" : "false") + "}";
                    await SendTextAsync(client, frame, ct).ConfigureAwait(false);
                }
                if (TryReadUsage(root, out var current))
                {
                    usage.Observe(current);
                    var frame = "{\"type\":\"usage\",\"seconds\":"
                        + current.DurationSeconds.ToString(CultureInfo.InvariantCulture) + "}";
                    await SendTextAsync(client, frame, ct).ConfigureAwait(false);
                }
                break;
            case "task-failed":
                // 标准模式统一在结算和释放会话后提示一次，客户端可以直接重开。
                if (standard is not null) return false;
                var header = root.GetProperty("header");
                var code = header.TryGetProperty("error_code", out var errorCode)
                    ? errorCode.GetString() ?? "task_failed" : "task_failed";
                var message = header.TryGetProperty("error_message", out var errorMessage)
                    ? errorMessage.GetString() ?? "语音识别失败" : "语音识别失败";
                await SendTextAsync(client, JsonSerializer.Serialize(new { type = "error", code, message }), ct)
                    .ConfigureAwait(false);
                return false;
        }
        return true;
    }

    private static async Task CloseClientAsync(WebSocket client, Task<WebSocketReceiveResult>? pendingRead)
    {
        if (client.State != WebSocketState.Open && pendingRead is null) return;
        try
        {
            // v198：关闭握手需要等客户端响应，超时后必须让端点归还会话和预算。
            using var grace = new CancellationTokenSource(ClientShutdownGrace);
            if (pendingRead is not null)
            {
                if (client.State is WebSocketState.Open or WebSocketState.CloseReceived)
                    await client.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "interrupted", grace.Token).ConfigureAwait(false);
                await pendingRead.WaitAsync(grace.Token).ConfigureAwait(false);
            }
            else
            {
                await client.CloseAsync(WebSocketCloseStatus.NormalClosure, "finished", grace.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            client.Abort();
        }
        catch (Exception)
        {
            // 客户端可能已断开，无需再次关闭。
        }
    }

    private static async Task TrySendErrorAsync(WebSocket client, string code, string message)
    {
        if (client.State != WebSocketState.Open) return;
        try
        {
            var json = "{\"type\":\"error\",\"code\":\"" + code + "\",\"message\":\"" + message + "\"}";
            using var grace = new CancellationTokenSource(ClientShutdownGrace);
            await SendTextAsync(client, json, grace.Token).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // 客户端已经离开时无法提示，不能阻塞后续结算。
        }
    }

    internal static Task SendTextAsync(WebSocket socket, string text, CancellationToken ct) =>
        socket.SendAsync(new ArraySegment<byte>(Encoding.UTF8.GetBytes(text)), WebSocketMessageType.Text, true, ct);

    private static bool TryParseStart(string text, out int sampleRate, out string language, out string? target)
    {
        sampleRate = SampleRate;
        target = null;
        language = "auto";
        try
        {
            using var json = JsonDocument.Parse(text);
            if (json.RootElement.ValueKind != JsonValueKind.Object
                || !json.RootElement.TryGetProperty("type", out var type)
                || type.GetString() != "start")
            {
                return false;
            }
            if (json.RootElement.TryGetProperty("sampleRate", out var rate)
                && rate.ValueKind == JsonValueKind.Number)
            {
                sampleRate = rate.GetInt32();
            }
            if (json.RootElement.Field("targetLanguage") is { ValueKind: JsonValueKind.String } requested)
                target = requested.GetString();
            if (json.RootElement.TryGetProperty("language", out var lang)
                && lang.ValueKind == JsonValueKind.String)
            {
                language = lang.GetString() ?? "auto";
            }
            return true;
        }
        catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException)
        {
            // 客户端可以发任意 JSON:1.5 或超出 int 的 sampleRate 会让 GetInt32 抛
            // FormatException,type 不是字符串会让 GetString 抛 InvalidOperationException。
            // 一个坏 start 帧只判为无效，不能让整个中继 500。
            return false;
        }
    }

    private static bool IsStop(string text)
    {
        try
        {
            using var json = JsonDocument.Parse(text);
            return json.RootElement.ValueKind == JsonValueKind.Object
                && json.RootElement.TryGetProperty("type", out var type)
                && type.ValueKind == JsonValueKind.String && type.GetString() == "stop";
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool TryReadSentence(JsonElement root, out int sentenceId, out string text, out bool final)
    {
        sentenceId = 0;
        text = string.Empty;
        final = false;
        // sentence_id/end_time 在部分帧上可以是 null(POC 崩过一次),全部防御式读。
        if (!root.TryGetProperty("payload", out var payload)
            || !payload.TryGetProperty("output", out var output)
            || !output.TryGetProperty("sentence", out var sentence)
            || sentence.ValueKind != JsonValueKind.Object)
        {
            return false;
        }
        if (sentence.TryGetProperty("sentence_id", out var id) && id.ValueKind == JsonValueKind.Number)
        {
            sentenceId = id.GetInt32();
        }
        if (sentence.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String)
        {
            text = t.GetString() ?? string.Empty;
        }
        if (sentence.TryGetProperty("sentence_end", out var end) && end.ValueKind == JsonValueKind.True)
        {
            final = true;
        }
        return true;
    }

    private static bool TryReadUsage(JsonElement root, out AsrUsage usage)
    {
        usage = default;
        if (!root.TryGetProperty("payload", out var payload)
            || !payload.TryGetProperty("usage", out var raw)
            || raw.ValueKind != JsonValueKind.Object)
        {
            return false;
        }
        var seconds = raw.TryGetProperty("duration", out var d) && d.ValueKind == JsonValueKind.Number
            ? d.GetInt32() : 0;
        var tokensIn = raw.TryGetProperty("input_tokens", out var i) && i.ValueKind == JsonValueKind.Number
            ? i.GetInt64() : 0;
        var tokensOut = raw.TryGetProperty("output_tokens", out var o) && o.ValueKind == JsonValueKind.Number
            ? o.GetInt64() : 0;
        usage = new AsrUsage(seconds, tokensIn, tokensOut);
        return true;
    }
}
