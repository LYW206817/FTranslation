using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using FastTranslation.Core.Speech;

namespace FastTranslation.App.Speech;

/// <summary>
/// 标准翻译与实时同传共用的网关 WebSocket 传输。
/// DashScope 的头与 payload 全留在服务端,这里换供应商不用动。
/// </summary>
public sealed class GatewaySpeechTransport : ISpeechTransport
{
    private const int MaxMessageBytes = 128 * 1024;
    private static readonly TimeSpan ConnectionStepTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan TailTimeout = TimeSpan.FromSeconds(4);
    private readonly Func<Task<string?>> _accessToken;
    private readonly Uri _gatewayBaseUri;
    private readonly string _deviceFingerprint;
    private readonly HttpClient? _sharedClient;
    private readonly CancellationTokenSource _closed = new();
    private ClientWebSocket? _socket;
    private Task _receiving = Task.CompletedTask;
    internal LocalSpeechTrace? SpeechTrace { get; init; }

    /// <param name="sharedClient">可选的共享 HttpClient(应用就一个);传了就不在每次会话里新建。
    /// 复用是为了不再每条会话漏一个连接池对象——预检是每次开始的固定动作(v81)。</param>
    public GatewaySpeechTransport(
        Func<Task<string?>> accessToken, Uri gatewayBaseUri, string deviceFingerprint, HttpClient? sharedClient = null)
    {
        ArgumentNullException.ThrowIfNull(accessToken);
        ArgumentNullException.ThrowIfNull(gatewayBaseUri);
        _accessToken = accessToken;
        _gatewayBaseUri = gatewayBaseUri;
        _deviceFingerprint = deviceFingerprint;
        _sharedClient = sharedClient;
    }

    public event Action<SpeechTransportEvent>? Received;

    public async Task ConnectAsync(SpeechSessionOptions options, CancellationToken ct = default)
    {
        // v222：重连预检期间旧接收循环仍可能交回字幕，先撤掉它的身份，再释放旧连接。
        var previous = Interlocked.Exchange(ref _socket, null);
        if (previous is not null) SpeechTrace?.Mark(new(SpeechPoint.Reconnect));
        previous?.Dispose();
        var token = await _accessToken().WaitAsync(ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("speech requires sign-in");
        var asr = SpeechUri(options.Mode);
        var probeUri = new UriBuilder(asr) { Scheme = asr.Scheme == "wss" ? "https" : "http" }.Uri;
        // 预检自己限时 10 秒:共享 HttpClient 的 Timeout 是 45 秒,不能让它拖着开始会话
        using var probeTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        probeTimeout.CancelAfter(ConnectionStepTimeout);
        await ProbeAsync(probeUri, token, options.Mode, probeTimeout.Token).ConfigureAwait(false);

        // ready 的等待从 start 发出后才开始，升级握手也需要独立的截止时间。
        using var openTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        openTimeout.CancelAfter(ConnectionStepTimeout);
        var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization", "Bearer " + token);
        socket.Options.SetRequestHeader("X-FT-Device", _deviceFingerprint);
        socket.Options.SetRequestHeader(SpeechTermsProtocol.Header, SpeechTermsProtocol.HeaderValue);
        try
        {
            await socket.ConnectAsync(asr, openTimeout.Token).ConfigureAwait(false);
        }
        catch
        {
            // 准备中的浮窗可能被关闭；连接失败时句柄还未交给会话收尾，必须从这里释放。
            socket.Dispose();
            throw;
        }
        _socket = socket;
        _receiving = PumpAsync(socket);
        var start = options.Mode == SpeechMode.Live
            ? JsonSerializer.Serialize(new { type = "start", sampleRate = options.SourceRate, targetLanguage = options.LiveTargetLanguage, notifyResume = true })
            : JsonSerializer.Serialize(new { type = "start", sampleRate = options.SourceRate, targetLanguage = options.LiveTargetLanguage });
        await SendTextAsync(socket, start, openTimeout.Token).ConfigureAwait(false);
    }

    public async Task SendAudioAsync(ReadOnlyMemory<byte> pcm, CancellationToken ct = default)
    {
        var socket = _socket ?? throw new InvalidOperationException("speech transport is not connected");
        // 收到 Close 后仍可能写入成功，但已经没有接收者能取回字幕。
        // 由下一包真实 PCM（包括设备给出的零值样本）触发原有的一次重连，无包时不主动建连。
        if (socket.State != WebSocketState.Open || _receiving.IsCompleted)
            throw new WebSocketException(WebSocketError.ConnectionClosedPrematurely);
        await socket.SendAsync(pcm, WebSocketMessageType.Binary, true, ct).ConfigureAwait(false);
        SpeechTrace?.Audio(SpeechPoint.Sent, pcm.Span);
    }

    public async Task StopAsync(CancellationToken ct = default)
    {
        var socket = _socket;
        if (socket is null)
            return;
        try
        {
            await SendTextAsync(socket, "{\"type\":\"stop\"}", ct).ConfigureAwait(false);
            // v224：CloseAsync 会抢走接收循环的尾句。由唯一的接收者读到 finished，再回关闭帧。
            await _receiving.WaitAsync(TailTimeout, ct).ConfigureAwait(false);
            if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is WebSocketException or TimeoutException or InvalidOperationException)
        {
            // 服务端往往抢先关连接;收尾失败不再重试。
        }
        finally
        {
            _closed.Cancel();
        }
    }

    public ValueTask DisposeAsync()
    {
        _closed.Cancel();
        _socket?.Abort();
        _socket?.Dispose();
        _closed.Dispose();
        return ValueTask.CompletedTask;
    }

    private Uri SpeechUri(SpeechMode mode)
    {
        var scheme = _gatewayBaseUri.Scheme == "https" ? "wss" : "ws";
        // base 已含 /v1。标准模式用双语协议，不向只返回识别原文的旧入口回退。
        var path = _gatewayBaseUri.AbsolutePath.TrimEnd('/') + (mode == SpeechMode.Standard ? "/asr/standard" : "/asr/live");
        return new UriBuilder(_gatewayBaseUri) { Scheme = scheme, Path = path }.Uri;
    }

    // 普通 GET 只有在闸门全过后才会因不是 WebSocket 请求收到 400；
    // 提前读出其他状态的拒绝原因，避免额度错误被握手失败掩盖。
    private async Task ProbeAsync(Uri uri, string token, SpeechMode mode, CancellationToken ct)
    {
        var client = _sharedClient ?? new HttpClient();
        try
        {
            using var probe = new HttpRequestMessage(HttpMethod.Get, uri);
            probe.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            probe.Headers.Add("X-FT-Device", _deviceFingerprint);
            probe.Headers.Add(SpeechTermsProtocol.Header, SpeechTermsProtocol.HeaderValue);
            using var response = await client.SendAsync(probe, ct).ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.BadRequest)
                throw new InvalidOperationException(await DescribeRefusalAsync(response, mode).ConfigureAwait(false));
        }
        finally
        {
            if (_sharedClient is null) client.Dispose();
        }
    }

    // 把网关在升级前给的状态码翻译成用户能懂的话;400 之外都视为拒绝
    private static async Task<string> DescribeRefusalAsync(HttpResponseMessage response, SpeechMode mode)
    {
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.ServiceUnavailable)
            return mode == SpeechMode.Standard ? "标准翻译暂不可用；若使用自建网关，请更新网关。"
                : "实时同传暂不可用，请稍后重试；若使用自建网关，请更新并启用实时同传。";
        if (response.StatusCode == HttpStatusCode.Conflict) return "当前实时同传权益需要更新客户端后才能使用。";
        if (response.StatusCode == HttpStatusCode.Forbidden) return "账号状态异常，请重新登录";
        if (response.StatusCode == HttpStatusCode.Unauthorized) return "登录已过期，请重新登录";
        if (response.StatusCode == HttpStatusCode.TooManyRequests)
        {
            var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            // v106: 网关在 429 上带 X-FT-Quota-Reason，区分月度/日额度；以前只判断
            // 「有没有这个头」就统一说「下月再来」，日额度耗尽的人会白等一个月。
            if (response.Headers.TryGetValues("X-FT-Quota-Reason", out var reasons))
            {
                return SpeechQuotaGate.DescribeQuotaReason(reasons.FirstOrDefault());
            }
            if (body.Contains("speech_busy", StringComparison.Ordinal)) return "已有语音会话在进行，请稍后再试";
            if (body.Contains("speech_capacity", StringComparison.Ordinal)) return "语音名额暂满，请稍后再试";
            if (body.Contains("budget_exhausted", StringComparison.Ordinal)) return "今日语音服务繁忙，明天再试";
            return "语音请求太频繁，请稍后再试";
        }
        return "无法连接语音服务（HTTP " + (int)response.StatusCode + "）";
    }

    private async Task PumpAsync(ClientWebSocket socket)
    {
        var buffer = new byte[8192];
        try
        {
            while (!_closed.IsCancellationRequested)
            {
                using var message = new MemoryStream();
                WebSocketReceiveResult result;
                do
                {
                    result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), _closed.Token).ConfigureAwait(false);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        SpeechTrace?.Mark(new(SpeechPoint.Lost));
                        return;
                    }
                    if (message.Length + result.Count > MaxMessageBytes || result.MessageType != WebSocketMessageType.Text)
                    {
                        if (ReferenceEquals(Volatile.Read(ref _socket), socket))
                            Received?.Invoke(new(SpeechTransportKind.Error, Message: "语音服务返回了异常数据，请重新开始。"));
                        return;
                    }
                    message.Write(buffer, 0, result.Count);
                }
                while (!result.EndOfMessage);

                if (TryParseEvent(message.GetBuffer().AsMemory(0, (int)message.Length), out var e))
                {
                    if (!ReferenceEquals(Volatile.Read(ref _socket), socket)) return;
                    if (SpeechTrace is { } trace) ObserveEvent(trace, e);
                    Received?.Invoke(e);
                    if (e.Kind is SpeechTransportKind.Error or SpeechTransportKind.Finished) return;
                }
                else SpeechTrace?.Mark(new(SpeechPoint.Error));
            }
        }
        catch (OperationCanceledException)
        {
            // 结束会话时由 _closed 取消接收。
        }
        catch (ObjectDisposedException) when (_closed.IsCancellationRequested || !ReferenceEquals(Volatile.Read(ref _socket), socket))
        {
            // 已被重连替换的套接字不再向本轮报告错误。
        }
        catch (WebSocketException)
        {
            // 服务端断开:协调器在下一拍发送时感知并走重连。
            if (ReferenceEquals(Volatile.Read(ref _socket), socket)) SpeechTrace?.Mark(new(SpeechPoint.Lost));
        }
    }

    private static void ObserveEvent(LocalSpeechTrace trace, SpeechTransportEvent e)
    {
        if (e.Kind == SpeechTransportKind.Caption)
        {
            trace.Text(SpeechPoint.CaptionIn, e.Text, e.Target, e.SentenceId, e.IsFinal);
            return;
        }
        var point = e.Kind switch
        {
            SpeechTransportKind.Ready => SpeechPoint.Ready,
            SpeechTransportKind.Finished => SpeechPoint.Finished,
            SpeechTransportKind.SpeechResumed => SpeechPoint.Stream,
            SpeechTransportKind.Usage => SpeechPoint.Usage,
            _ => SpeechPoint.Error
        };
        trace.Mark(new(point, e.SentenceId, DurationMs: e.SwitchWaitMs));
    }

    private static async Task SendTextAsync(ClientWebSocket socket, string text, CancellationToken ct)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        await socket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
    }

    private static bool TryParseEvent(ReadOnlyMemory<byte> json, out SpeechTransportEvent e)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object && ReadEvent(root) is { } parsed)
            {
                e = parsed;
                return true;
            }
        }
        catch (JsonException)
        {
            // 每帧都是独立快照，丢弃损坏的这一帧即可，不能中断接收后续字幕。
        }
        e = new(SpeechTransportKind.Error);
        return false;
    }

    private static SpeechTransportEvent? ReadEvent(JsonElement root) => ReadOptionalString(root, "type") switch
    {
        "ready" => new(SpeechTransportKind.Ready, TargetLanguage: ReadOptionalString(root, "targetLanguage"),
            CharsPerSecond: ReadInt32(root, "charsPerSecond")),
        "finished" => new(SpeechTransportKind.Finished),
        "caption" => ReadCaption(root),
        "speechResumed" when ReadInt32(root, "id") is int id and > 0 => new(SpeechTransportKind.SpeechResumed, id)
        {
            SwitchWaitMs = ReadInt32(root, "switchWaitMs") is int elapsed and >= 0 ? elapsed : null,
            StartsNewStream = root.TryGetProperty("startsNewStream", out var starts) && starts.ValueKind == JsonValueKind.True
        },
        "usage" => new(SpeechTransportKind.Usage,
            Seconds: root.TryGetProperty("seconds", out var seconds) && seconds.ValueKind == JsonValueKind.Number
                ? seconds.GetDouble() : 0),
        "error" => new(SpeechTransportKind.Error,
            Code: ReadOptionalString(root, "code") ?? "", Message: ReadOptionalString(root, "message") ?? ""),
        _ => null,
    };

    private static SpeechTransportEvent? ReadCaption(JsonElement root)
    {
        if (ReadInt32(root, "id") is not int id || id < 0
            || !root.TryGetProperty("text", out var source) || source.ValueKind != JsonValueKind.String
            || !root.TryGetProperty("target", out var target) || target.ValueKind != JsonValueKind.String)
            return null;

        // 只有一侧的提示不足以配对，旧网关仍可按整条显示。
        var cue = ReadInt32(root, "sourceStart") is int sourceStart && ReadInt32(root, "targetStart") is int targetStart
            ? new CaptionStart(sourceStart, targetStart) : default;
        return new(SpeechTransportKind.Caption, id, source.GetString() ?? "",
            root.TryGetProperty("final", out var done) && done.ValueKind == JsonValueKind.True,
            Target: target.GetString() ?? "", Cue: cue,
            Recovered: root.TryGetProperty("recovered", out var recovered) && recovered.ValueKind == JsonValueKind.True,
            IsAfterGap: root.TryGetProperty("afterGap", out var gap) && gap.ValueKind == JsonValueKind.True);
    }

    private static int? ReadInt32(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)
            ? number : null;

    private static string? ReadOptionalString(JsonElement root, string name)
    {
        // 旧网关缺少 ready.targetLanguage 才返回 null；显式的非法值不能误判为旧版。
        if (!root.TryGetProperty(name, out var value)) return null;
        return value.ValueKind == JsonValueKind.String ? value.GetString() : "";
    }
}
