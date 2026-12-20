using System.Globalization;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using FastTranslation.Server.Domain;
using FastTranslation.Server.Storage;

namespace FastTranslation.Server.Gateway;

/// <summary>旧版识别会话的记账结果。Recorded 表示本次扣除了字符额度，不表示上游是否报告过用量。</summary>
public sealed record SpeechRelayResult(bool Recorded, long QuotaChars, long CostMicros, double? DurationSeconds);

/// <summary>
/// 语音中继:客户端只认 5 种帧(设计 §6.1),DashScope 的 run-task 协议全部留在这里,
/// 以后换讯飞/腾讯只改这一个类。上游用量只出现在 result-generated 帧上(会话累计,
/// task-finished 帧没有——POC 实证),所以客户端半路断掉也要把见过的用量记账。
/// </summary>
public sealed class DashScopeSpeechGateway
{
    /// <summary>DashScope 一帧 result-generated 里报的用量(会话累计)。</summary>
    private readonly record struct AsrUsage(int DurationSeconds, long InputTokens, long OutputTokens);
    private const int FrameBufferBytes = 64 * 1024;
    private static readonly TimeSpan FinishGrace = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan PumpGrace = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan ClientShutdownGrace = TimeSpan.FromSeconds(2);

    private readonly SpeechOptions _options;
    private readonly string _apiKey;
    private readonly Func<CancellationToken, Task<WebSocket>> _connectUpstream;

    public DashScopeSpeechGateway(SpeechOptions options, string apiKey,
        Func<CancellationToken, Task<WebSocket>>? connectUpstream = null)
    {
        _options = options;
        _apiKey = apiKey;
        _connectUpstream = connectUpstream ?? ConnectDashScopeAsync;
    }

    /// <summary>转发旧版识别会话，并在上游收尾后结算已观察到的累计用量。</summary>
    /// <param name="sessionSeconds">本次会话允许的最长秒数（已按剩余额度截断，见 SpeechQuota）。</param>
    public async Task<SpeechRelayResult> RelayAsync(WebSocket client, Guid userId, Guid deviceId,
        AccountStore store, ServerDatabase database, int sessionSeconds, Guid? quotaId, string speechSource, CancellationToken requestAborted)
    {
        // 硬顶从进入中继开始计算，不能因等待 start 或上游握手而延长可用时长。
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        timeout.CancelAfter(TimeSpan.FromSeconds(sessionSeconds));
        var recognition = new RecognitionTask(this);
        var usage = new SessionUsage(_options, store, database, userId, deviceId, quotaId, speechSource);
        SpeechRelayResult result;
        try
        {
            await recognition.ForwardAsync(client, usage, timeout.Token).ConfigureAwait(false);
        }
        catch (WebSocketException)
        {
            // 客户端断开也可能同时取消请求；不能用取消状态过滤，否则正常断连会漏成 500。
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
            await recognition.FinishAsync().ConfigureAwait(false);
            result = usage.Complete(sessionSeconds);
            await CloseClientAsync(client).ConfigureAwait(false);
        }
        return result;
    }

    /// <summary>默认上游:DashScope WebSocket。Key 是网关自己的,永远不发给客户端。</summary>
    private async Task<WebSocket> ConnectDashScopeAsync(CancellationToken ct)
    {
        var ws = new ClientWebSocket();
        ws.Options.SetRequestHeader("Authorization", "Bearer " + _apiKey);
        if (_options.WorkspaceId.Length > 0)
        {
            ws.Options.SetRequestHeader("X-DashScope-Workspace", _options.WorkspaceId);
        }
        await ws.ConnectAsync(new Uri(_options.WsUrl), ct).ConfigureAwait(false);
        return ws;
    }

    private sealed class RecognitionTask(DashScopeSpeechGateway gateway)
    {
        private readonly byte[] _buffer = new byte[FrameBufferBytes];
        private WebSocket? _upstream;
        private Task _pump = Task.CompletedTask;
        private string _taskId = string.Empty;
        private bool _finishSent;

        internal async Task ForwardAsync(WebSocket client, SessionUsage usage, CancellationToken ct)
        {
            while (client.State == WebSocketState.Open && !ct.IsCancellationRequested)
            {
                var received = await client.ReceiveAsync(new ArraySegment<byte>(_buffer), ct).ConfigureAwait(false);
                if (received.MessageType == WebSocketMessageType.Close) return;
                if (received.MessageType != WebSocketMessageType.Text)
                {
                    if (_upstream is not null && received.Count > 0)
                    {
                        await _upstream.SendAsync(new ArraySegment<byte>(_buffer, 0, received.Count),
                            WebSocketMessageType.Binary, received.EndOfMessage, ct).ConfigureAwait(false);
                    }
                    continue;
                }

                var text = Encoding.UTF8.GetString(_buffer, 0, received.Count);
                if (TryParseStart(text, out var sampleRate, out var language) && _upstream is null)
                {
                    _upstream = await gateway._connectUpstream(ct).ConfigureAwait(false);
                    await SendRunTaskAsync(_upstream, sampleRate, language, ct).ConfigureAwait(false);
                    _pump = PumpUpstreamAsync(client, _upstream, usage, ct);
                }
                else if (IsStop(text) && _upstream is not null)
                {
                    // 发送中断时无法确定对端是否收到了 finish-task，不能在收尾时再发一次。
                    _finishSent = true;
                    await SendFinishTaskAsync(_upstream, ct).ConfigureAwait(false);
                    return;
                }
            }
        }

        internal async Task FinishAsync()
        {
            if (_upstream is null) return;
            if (!_finishSent)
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
                await _pump.WaitAsync(PumpGrace).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // 泵超时或失败都不能跳过结算；未收到用量走旧版墙钟规则。
            }
            _upstream.Dispose();
        }

        private Task SendRunTaskAsync(WebSocket upstream, int sampleRate, string language, CancellationToken ct)
        {
            _taskId = Guid.NewGuid().ToString("D");
            // 自动识别不带语种提示；显式语种来自客户端，必须转义以隔离上游参数。
            var hints = string.Equals(language, "auto", StringComparison.Ordinal)
                ? string.Empty
                : ",\"language_hints\":[" + JsonSerializer.Serialize(language) + "]";
            var frame = "{\"header\":{\"action\":\"run-task\",\"task_id\":\"" + _taskId
                + "\",\"streaming\":\"duplex\"},\"payload\":{\"task_group\":\"audio\",\"task\":\"asr\","
                + "\"function\":\"recognition\",\"model\":\"" + gateway._options.Model
                + "\",\"parameters\":{\"format\":\"pcm\",\"sample_rate\":"
                + sampleRate.ToString(CultureInfo.InvariantCulture) + hints + "},\"input\":{}}}";
            return SendTextAsync(upstream, frame, ct);
        }

        private Task SendFinishTaskAsync(WebSocket upstream, CancellationToken ct) =>
            SendTextAsync(upstream, "{\"header\":{\"action\":\"finish-task\",\"task_id\":\"" + _taskId
                + "\",\"streaming\":\"duplex\"},\"payload\":{\"input\":{}}}", ct);
    }

    private sealed class SessionUsage(SpeechOptions options, AccountStore store, ServerDatabase database,
        Guid userId, Guid deviceId, Guid? quotaId, string speechSource)
    {
        private readonly DateTimeOffset _startedAtUtc = DateTimeOffset.UtcNow;
        // v127：泵的限时等待结束后，迟到的用量与最低时长结算仍可能并发。
        // 同一把锁覆盖读累计值、写入增量和推进游标，避免重复扣费或丢增量。
        private readonly Lock _gate = new();
        private AsrUsage? _latest;
        private AsrUsage _billed;
        private long _billedChars;
        private long _billedCost;

        internal void Observe(AsrUsage usage)
        {
            lock (_gate)
            {
                _latest = usage;
                Bill(usage);
            }
        }

        internal SpeechRelayResult Complete(int sessionSeconds)
        {
            lock (_gate)
            {
                // v82：旧版 ASR 未报告用量时按墙钟兜底，防止连上就断绕过额度。
                // 同传使用独立的 LiveTranslationUsage，不能套用这条规则。
                var usage = _latest ?? new AsrUsage(
                    Math.Min(Math.Max(0, (int)(DateTimeOffset.UtcNow - _startedAtUtc).TotalSeconds), sessionSeconds), 0, 0);
                Bill(usage with { DurationSeconds = Math.Max(usage.DurationSeconds, options.MinSeconds) });
                return new SpeechRelayResult(_billedChars > 0, _billedChars, _billedCost, usage.DurationSeconds);
            }
        }

        private void Bill(AsrUsage usage)
        {
            // 上游给出会话累计量，按增量实时入账；额度按秒折算字符，网关成本按 token 估算。
            var seconds = Math.Max(usage.DurationSeconds, _billed.DurationSeconds);
            var deltaSeconds = seconds - _billed.DurationSeconds;
            var deltaIn = Math.Max(0L, usage.InputTokens - _billed.InputTokens);
            var deltaOut = Math.Max(0L, usage.OutputTokens - _billed.OutputTokens);
            if (deltaSeconds == 0 && deltaIn == 0 && deltaOut == 0) return;

            var chars = (long)deltaSeconds * options.QuotaCharsPerSecond;
            var cost = Pricing.TextCostMicros(options.Model, deltaIn, deltaOut);
            store.RecordUsage(userId, deviceId, (int)Math.Min(chars, int.MaxValue), options.Model,
                (int)Math.Min(deltaIn, int.MaxValue), (int)Math.Min(deltaOut, int.MaxValue),
                cost, database.NowUnix, source: speechSource, reservationId: quotaId, completeReservation: false);
            _billed = usage with { DurationSeconds = seconds };
            _billedChars += chars;
            _billedCost += cost;
        }
    }

    private static async Task PumpUpstreamAsync(WebSocket client, WebSocket upstream, SessionUsage usage, CancellationToken ct)
    {
        var buffer = new byte[FrameBufferBytes];
        // v82：带 words 的长句终稿可能跨帧，必须等整条消息拼完再解析，否则会丢失终稿。
        using var textBuffer = new MemoryStream();
        try
        {
            while (upstream.State == WebSocketState.Open && !ct.IsCancellationRequested)
            {
                var received = await upstream.ReceiveAsync(new ArraySegment<byte>(buffer), ct).ConfigureAwait(false);
                if (received.MessageType == WebSocketMessageType.Close) return;
                if (received.MessageType != WebSocketMessageType.Text) continue;

                textBuffer.Write(buffer, 0, received.Count);
                while (!received.EndOfMessage)
                {
                    received = await upstream.ReceiveAsync(new ArraySegment<byte>(buffer), ct).ConfigureAwait(false);
                    if (received.MessageType != WebSocketMessageType.Text) break;
                    textBuffer.Write(buffer, 0, received.Count);
                }

                using var json = JsonDocument.Parse(textBuffer.GetBuffer().AsMemory(0, (int)textBuffer.Length));
                textBuffer.SetLength(0);
                if (!await ForwardEventAsync(client, json.RootElement, usage, ct).ConfigureAwait(false)) return;
            }
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            // 会话到期或请求中止，调用方统一收尾。
        }
    }

    private static async Task<bool> ForwardEventAsync(WebSocket client, JsonElement root, SessionUsage usage, CancellationToken ct)
    {
        if (!root.TryGetProperty("header", out var header) || !header.TryGetProperty("event", out var evt))
            return true;

        switch (evt.GetString())
        {
            case "task-started":
                await SendTextAsync(client, "{\"type\":\"ready\"}", ct).ConfigureAwait(false);
                break;
            case "result-generated":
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
            case "task-finished":
                return false;
            case "task-failed":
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

    private static async Task CloseClientAsync(WebSocket client)
    {
        if (client.State != WebSocketState.Open) return;
        try
        {
            // v198：关闭握手需要等客户端响应，超时后必须让端点归还会话和预算。
            using var grace = new CancellationTokenSource(ClientShutdownGrace);
            await client.CloseAsync(WebSocketCloseStatus.NormalClosure, "finished", grace.Token).ConfigureAwait(false);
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

    private static Task SendTextAsync(WebSocket socket, string text, CancellationToken ct) =>
        socket.SendAsync(new ArraySegment<byte>(Encoding.UTF8.GetBytes(text)), WebSocketMessageType.Text, true, ct);

    private static bool TryParseStart(string text, out int sampleRate, out string language)
    {
        sampleRate = 16000;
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
                && type.GetString() == "stop";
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
