using System.Net.WebSockets;
using System.Text.Json;
using FastTranslation.Core.Speech;
using FastTranslation.Server.Storage;

namespace FastTranslation.Server.Gateway;

internal interface ILiveTranslationConnector
{
    Task<WebSocket> ConnectAsync(Uri endpoint, string apiKey, CancellationToken ct);
}

internal sealed class LiveTranslationConnector : ILiveTranslationConnector
{
    public async Task<WebSocket> ConnectAsync(Uri endpoint, string apiKey, CancellationToken ct)
    {
        var socket = new ClientWebSocket();
        try
        {
            socket.Options.SetRequestHeader("Authorization", "Bearer " + apiKey);
            await socket.ConnectAsync(endpoint, ct).ConfigureAwait(false);
            return socket;
        }
        catch
        {
            // 握手前尚未把所有权交给中继，失败也要释放底层连接。
            socket.Dispose();
            throw;
        }
    }
}

/// <summary>一条双语同传连接。上游只能收到网关生成的固定配置、PCM 和结束信号。</summary>
internal sealed class DashScopeLiveTranslationGateway(SpeechOptions options, ILiveTranslationConnector connector,
    Uri endpoint, string apiKey)
{
    private static readonly TimeSpan SetupTimeout = TimeSpan.FromSeconds(9);
    private static readonly TimeSpan FinishTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan NotifyTimeout = TimeSpan.FromSeconds(1);
    private readonly byte[] _input = new byte[64 * 1024];
    private readonly byte[] _output = new byte[128 * 1024];
    private readonly LiveCaptionAssembler _captions = new();
    private string _targetLanguage = LiveTargetCodes.Default;
    private Task<Frame>? _clientRead;
    private Task<Frame>? _modelRead;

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
            using var model = await connector.ConnectAsync(endpoint, apiKey, lifetime.Token).ConfigureAwait(false);
            await ConfigureAsync(model, lifetime.Token).ConfigureAwait(false);
            await SendAsync(client, new { type = "ready", targetLanguage = _targetLanguage, charsPerSecond = rate }, lifetime.Token).ConfigureAwait(false);
            var duration = TimeSpan.FromSeconds(sessionSeconds);
            lifetime.CancelAfter(duration + FinishTimeout);
            limit = await StreamAsync(client, model, usage, duration, lifetime).ConfigureAwait(false);
            finished = true;
        }
        catch (Exception ex) when (ex is WebSocketException or IOException or JsonException
            or InvalidDataException or OperationCanceledException or HttpRequestException)
        {
            // 上游的报错可能含内部标识和原文。下行只给固定错误，绝不透传内容。
        }
        finally
        {
            try
            {
                var seconds = usage.Complete(finished);
                releaseSession();
                if (!ct.IsCancellationRequested && client.State == WebSocketState.Open)
                    await NotifyEndAsync(client, finished, limit, seconds).ConfigureAwait(false);
            }
            finally
            {
                // 收尾消息发完才能取消客户端读取；提前取消可能同时中止同一 WebSocket 上的发送。
                await lifetime.CancelAsync().ConfigureAwait(false);
                await ObserveReadAsync(_clientRead).ConfigureAwait(false);
                await ObserveReadAsync(_modelRead).ConfigureAwait(false);
            }
        }
    }

    private static string ReadTarget(Frame start)
    {
        var frame = start.Json();
        if (frame.String("type") != "start" || frame.Number("sampleRate") != 16000)
            throw new InvalidDataException("Expected a 16 kHz start frame.");
        // v226：只有旧客户端缺字段才沿用中文。显式错误不可静默改译，也不能为它打开计费连接。
        if (!frame.TryGetProperty("targetLanguage", out _)) return LiveTargetCodes.Default;
        var target = frame.String("targetLanguage");
        if (!LiveTargetCodes.IsSupported(target)) throw new InvalidDataException("Unsupported live target language.");
        return target;
    }

    private async Task ConfigureAsync(WebSocket model, CancellationToken ct)
    {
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
                        // v274：短视频切换常只有几百毫秒的停顿。仅同传用百炼 server_vad 的最短有效静音时长，连续音频仍由模型判句。
                        turn_detection = new { type = "server_vad", silence_duration_ms = 200 }
                    }
                },
                translation = new { language = _targetLanguage }
            }
        }, ct).ConfigureAwait(false);
        while (true)
        {
            var frame = (await ReceiveAsync(model, _output, ct).ConfigureAwait(false)).Json();
            if (frame.String("type") == "session.created") continue;
            if (frame.String("type") != "session.updated")
                throw new InvalidDataException("Expected a session update.");
            CheckSession(frame.Field("session"));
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

    private async Task<bool> StreamAsync(WebSocket client, WebSocket model, LiveTranslationUsage usage,
        TimeSpan duration, CancellationTokenSource lifetime)
    {
        var ct = lifetime.Token;
        var deadline = Task.Delay(duration, ct);
        // 两侧各挂一次读取，写入和用量只在本循环串行处理。两边同时就绪时先出字幕再送下一块，
        // 防止持续有 PCM 入队导致字幕饿死；未完成的读取不能复用其缓冲区。
        while (!deadline.IsCompleted && usage.AvailableBytes > 0)
        {
            _clientRead ??= ReceiveAsync(client, _input, ct);
            _modelRead ??= ReceiveAsync(model, _output, ct);
            await Task.WhenAny(_modelRead, _clientRead, deadline).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (_modelRead.IsCompleted)
            {
                if (await ReadModelAsync(client, usage, ct).ConfigureAwait(false))
                    throw new InvalidDataException("Session ended before finish.");
            }
            if (!_clientRead.IsCompleted) continue;
            var frame = await _clientRead.ConfigureAwait(false);
            _clientRead = null;
            if (frame.Type == WebSocketMessageType.Text && frame.Json().String("type") == "stop") break;
            if (frame.Type != WebSocketMessageType.Binary || frame.Data.Length == 0 || frame.Data.Length % 2 != 0)
                throw new InvalidDataException("Expected a PCM16 block.");
            var bytes = (int)Math.Min(frame.Data.Length, usage.AvailableBytes);
            await SendAsync(model, new { type = "input_audio_buffer.append", audio = frame.Data[..bytes] }, ct)
                .ConfigureAwait(false);
            usage.Sent(bytes);
        }

        // 直接关连接会丢最后一句。只发送一次 finish，继续读完已在途的增量与用量。
        var limit = deadline.IsCompleted || usage.AvailableBytes == 0;
        lifetime.CancelAfter(FinishTimeout);
        await SendAsync(model, new { type = "session.finish" }, ct).ConfigureAwait(false);
        do
        {
            _modelRead ??= ReceiveAsync(model, _output, ct);
        } while (!await ReadModelAsync(client, usage, ct).ConfigureAwait(false));
        return limit;
    }

    private async Task<bool> ReadModelAsync(WebSocket client, LiveTranslationUsage usage, CancellationToken ct)
    {
        var read = _modelRead ?? throw new InvalidOperationException("Missing model read.");
        _modelRead = null;
        var frame = (await read.ConfigureAwait(false)).Json();
        var type = frame.String("type");
        if (type == "session.finished") return true;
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
            if (usage.Observe(response.Field("usage")) is { } seconds)
                await SendAsync(client, new { type = "usage", seconds }, ct).ConfigureAwait(false);
            if (response.String("status") is not ("" or "completed")
                || response.Field("output").Items().Any(item => item.Field("content").Items().Any(c => c.String("type") == "audio")))
                throw new InvalidDataException("Translation was not completed as text.");
        }
        foreach (var line in _captions.Apply(frame))
        {
            usage.HasCaption = true;
            await SendAsync(client, new
            {
                type = "caption", id = line.Id, text = line.Text, target = line.Target, final = line.Final,
                sourceStart = line.SourceStart, targetStart = line.TargetStart
            }, ct).ConfigureAwait(false);
        }
        return false;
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
        catch (Exception ex) when (ex is WebSocketException or IOException or OperationCanceledException
            or InvalidDataException or ObjectDisposedException)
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
