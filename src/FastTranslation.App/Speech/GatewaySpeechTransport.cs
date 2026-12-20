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
/// 对自建网关的实时同传 WebSocket 传输。
/// DashScope 的头与 payload 全留在服务端,这里换供应商不用动。
/// </summary>
public sealed class GatewaySpeechTransport : ISpeechTransport
{
    private const int MaxMessageBytes = 128 * 1024;
    private static readonly TimeSpan TailTimeout = TimeSpan.FromSeconds(4);
    private readonly Func<Task<string?>> _accessToken;
    private readonly Uri _gatewayBaseUri;
    private readonly string _deviceFingerprint;
    private readonly HttpClient? _sharedClient;
    private readonly CancellationTokenSource _closed = new();
    private ClientWebSocket? _socket;
    private Task _receiving = Task.CompletedTask;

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
        Interlocked.Exchange(ref _socket, null)?.Dispose();
        var token = await _accessToken().ConfigureAwait(false)
            ?? throw new InvalidOperationException("speech requires sign-in");
        // 升级前先发一次普通 GET:网关把 401/403/429/503 以普通 HTTP 状态给出,
        // 400(非 WS 请求)才是闸门全过的绿灯——额度类失败在这里就能拿到明确文案,
        // 不用等 WS 握手莫名其妙地失败
        var asr = LiveUri();
        var probeUri = new UriBuilder(asr) { Scheme = asr.Scheme == "wss" ? "https" : "http" }.Uri;
        // 预检自己限时 10 秒:共享 HttpClient 的 Timeout 是 45 秒,不能让它拖着开始会话
        using var probeTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        probeTimeout.CancelAfter(TimeSpan.FromSeconds(10));
        var probeClient = _sharedClient ?? new HttpClient();
        try
        {
            using var probe = new HttpRequestMessage(HttpMethod.Get, probeUri);
            probe.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            probe.Headers.Add("X-FT-Device", _deviceFingerprint);
            using var probeResponse = await probeClient.SendAsync(probe, probeTimeout.Token).ConfigureAwait(false);
            if (probeResponse.StatusCode != HttpStatusCode.BadRequest)
            {
                throw new InvalidOperationException(await DescribeRefusalAsync(probeResponse).ConfigureAwait(false));
            }
        }
        finally
        {
            if (_sharedClient is null)
            {
                probeClient.Dispose();
            }
        }

        var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization", "Bearer " + token);
        socket.Options.SetRequestHeader("X-FT-Device", _deviceFingerprint);
        try
        {
            await socket.ConnectAsync(asr, ct).ConfigureAwait(false);
        }
        catch
        {
            // 准备中的浮窗可能被关闭；连接失败时句柄还未交给会话收尾，必须从这里释放。
            socket.Dispose();
            throw;
        }
        _socket = socket;
        _receiving = PumpAsync(socket);
        var start = JsonSerializer.Serialize(new { type = "start", sampleRate = options.SourceRate, targetLanguage = options.LiveTargetLanguage });
        await SendTextAsync(socket, start, ct).ConfigureAwait(false);
    }

    public async Task SendAudioAsync(ReadOnlyMemory<byte> pcm, CancellationToken ct = default)
    {
        var socket = _socket ?? throw new InvalidOperationException("speech transport is not connected");
        await socket.SendAsync(pcm, WebSocketMessageType.Binary, true, ct).ConfigureAwait(false);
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

    private Uri LiveUri()
    {
        var scheme = _gatewayBaseUri.Scheme == "https" ? "wss" : "ws";
        // base 已含 /v1，不能再拼一次。新客户端从不请求旧 ASR 路径。
        var path = _gatewayBaseUri.AbsolutePath.TrimEnd('/') + "/asr/live";
        return new UriBuilder(_gatewayBaseUri) { Scheme = scheme, Path = path }.Uri;
    }

    // 把网关在升级前给的状态码翻译成用户能懂的话;400 之外都视为拒绝
    private static async Task<string> DescribeRefusalAsync(HttpResponseMessage response)
    {
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.ServiceUnavailable)
            return "实时同传暂不可用，请稍后重试；若使用自建网关，请更新并启用实时同传。";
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
            if (body.Contains("speech_capacity", StringComparison.Ordinal)) return "同传名额暂满，请稍后再试";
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
                        return;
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
                    Received?.Invoke(e);
                    if (e.Kind is SpeechTransportKind.Error or SpeechTransportKind.Finished) return;
                }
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
        }
    }

    private static async Task SendTextAsync(ClientWebSocket socket, string text, CancellationToken ct)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        await socket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
    }

    private static bool TryParseEvent(ReadOnlyMemory<byte> json, out SpeechTransportEvent e)
    {
        e = new SpeechTransportEvent(SpeechTransportKind.Error);
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != System.Text.Json.JsonValueKind.Object
                || !root.TryGetProperty("type", out var type)
                || type.ValueKind != System.Text.Json.JsonValueKind.String)
            {
                return false;
            }

            switch (type.GetString())
            {
                case "ready":
                    // 旧网关不回传目标；显式发来的非法值不能被误判为旧版。
                    string? language = null;
                    if (root.TryGetProperty("targetLanguage", out var confirmed))
                        language = confirmed.ValueKind == JsonValueKind.String ? confirmed.GetString() : "";
                    e = new SpeechTransportEvent(SpeechTransportKind.Ready, TargetLanguage: language);
                    return true;
                case "finished":
                    e = new SpeechTransportEvent(SpeechTransportKind.Finished);
                    return true;
                case "caption":
                {
                    if (!root.TryGetProperty("id", out var number) || number.ValueKind != JsonValueKind.Number
                        || !number.TryGetInt32(out var id) || id < 0
                        || !root.TryGetProperty("text", out var source) || source.ValueKind != JsonValueKind.String
                        || !root.TryGetProperty("target", out var target) || target.ValueKind != JsonValueKind.String)
                        return false;
                    // 只有一侧的提示不足以配对，旧网关仍可按整条显示。
                    var cue = root.TryGetProperty("sourceStart", out var a) && a.ValueKind == JsonValueKind.Number
                        && a.TryGetInt32(out var sourceStart) && root.TryGetProperty("targetStart", out var b)
                        && b.ValueKind == JsonValueKind.Number && b.TryGetInt32(out var targetStart)
                        ? new CaptionStart(sourceStart, targetStart) : default;
                    e = new(SpeechTransportKind.Caption, id, source.GetString() ?? "",
                        root.TryGetProperty("final", out var done) && done.ValueKind == JsonValueKind.True,
                        Target: target.GetString() ?? "", Cue: cue);
                    return true;
                }
                case "usage":
                {
                    var seconds = root.TryGetProperty("seconds", out var secondsEl) && secondsEl.ValueKind == System.Text.Json.JsonValueKind.Number
                        ? secondsEl.GetDouble() : 0;
                    e = new SpeechTransportEvent(SpeechTransportKind.Usage, Seconds: seconds);
                    return true;
                }
                case "error":
                {
                    var code = root.TryGetProperty("code", out var codeEl) && codeEl.ValueKind == System.Text.Json.JsonValueKind.String
                        ? codeEl.GetString() ?? "" : "";
                    var text = root.TryGetProperty("message", out var messageEl) && messageEl.ValueKind == System.Text.Json.JsonValueKind.String
                        ? messageEl.GetString() ?? "" : "";
                    e = new SpeechTransportEvent(SpeechTransportKind.Error, Code: code, Message: text);
                    return true;
                }
                default:
                    return false;
            }
        }
        catch (System.Text.Json.JsonException)
        {
            return false;
        }
    }
}
