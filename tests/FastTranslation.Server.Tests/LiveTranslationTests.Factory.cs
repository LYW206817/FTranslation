using System.Buffers.Binary;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text.Json;
using FastTranslation.Server.Api;
using FastTranslation.Server.Domain;
using FastTranslation.Server.Gateway;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace FastTranslation.Server.Tests;

// xUnit 按类调度。会话、句子处理、连接切换三组共用协议辅助方法，各自创建独立的服务和套接字。
public abstract partial class LiveTranslationTestBase
{
    internal sealed class LiveFactory(string workspace = "workspace", string rate = "2", int maxSeconds = 30, int dailyBudgetMicros = 2_000_000, bool withCheckout = false)
        : SpeechGatewayFactory, ILiveTranslationConnector, IStandardSpeechConnector
    {
        private (FakeWebSocket Model, FakeWebSocket Gateway) _pair = FakeWebSocket.CreatePair();

        private (FakeWebSocket Model, FakeWebSocket Gateway) _standard = FakeWebSocket.CreatePair();
        internal override bool UseSeededSpeechAccount => !withCheckout;
        protected override int QuotaCharsPerSecond => withCheckout ? 50 : 20;
        private readonly string _qr = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "ft-voice-" + Guid.NewGuid().ToString("N") + ".png");
        public FakeWebSocket StandardSocket => _standard.Model;

        internal void PrepareNextStandardSession() => _standard = FakeWebSocket.CreatePair();
        public FakeWebSocket UpstreamSocket => _pair.Model;
        public Uri? Endpoint { get; private set; }
        internal Func<CancellationToken, Task<WebSocket>>? OnSwitch { get; set; }
        internal TimeSpan InitialConnectDelay { get; set; }
        public TimeProvider PreparationClock { get; init; } = TimeProvider.System;
        internal Action<CancellationToken>? OnPrepare { get; set; }
        internal Func<Task>? AfterPreparationCanceledAsync { get; set; }
        internal int Connections { get; private set; }
        internal Action<IWebHostBuilder>? ConfigureTrial { get; init; }

        internal void ResetSession()
        {
            _pair.Model.Dispose();
            _pair.Gateway.Dispose();
            _standard.Model.Dispose();
            _standard.Gateway.Dispose();
            _pair = FakeWebSocket.CreatePair();
            PrepareNextStandardSession();
            Upstream.Reset();
            Connections = 0;
            Endpoint = null;
            OnSwitch = null;
            InitialConnectDelay = TimeSpan.Zero;
            OnPrepare = null;
            AfterPreparationCanceledAsync = null;
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            ConfigureTrial?.Invoke(builder);
            if (withCheckout)
                File.WriteAllBytes(_qr, Convert.FromBase64String(
                    "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+/p9sAAAAASUVORK5CYII="));
            const string prefix = "Server:Gateway:Speech:";
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                [prefix + "WorkspaceId"] = workspace,
                [prefix + "DailyBudgetMicros"] = dailyBudgetMicros.ToString(System.Globalization.CultureInfo.InvariantCulture),
                // 留够第二次预检的额度，以便单独验证两种模式共享并发名额。
                [prefix + "MaxSecondsPerSession"] = maxSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture),
                [prefix + "LiveTranslation:Enabled"] = "true",
                ["Server:Payment:WeChatQrPath"] = withCheckout ? _qr : "",
                // 合成费率仅用于审计增量换算，与实际运营配置无关。
                [prefix + "LiveTranslation:AudioInputPerMillionTokens"] = rate,
                [prefix + "LiveTranslation:TextOutputPerMillionTokens"] = "3"
            }));
            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton<ILiveTranslationConnector>(this);
                services.AddSingleton<IStandardSpeechConnector>(this);
            });
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing && withCheckout) File.Delete(_qr);
        }

        public Task<WebSocket> ConnectAsync(SpeechOptions options, string apiKey, CancellationToken ct)
        {
            Assert.Equal(UpstreamKey, apiKey);
            return Task.FromResult<WebSocket>(_standard.Gateway);
        }

        public async Task<WebSocket> ConnectAsync(Uri endpoint, string apiKey, Task? allowUpgrade, CancellationToken ct)
        {
            if (allowUpgrade is not null)
            {
                OnPrepare?.Invoke(ct);
                try { await allowUpgrade.WaitAsync(ct); }
                catch (OperationCanceledException) when (AfterPreparationCanceledAsync is not null)
                {
                    await AfterPreparationCanceledAsync();
                    throw;
                }
            }
            Endpoint = endpoint;
            Assert.Equal(UpstreamKey, apiKey);
            if (Connections == 0 && InitialConnectDelay > TimeSpan.Zero) await Task.Delay(InitialConnectDelay, ct);
            if (++Connections > 1 && OnSwitch is not null) return await OnSwitch(ct);
            return _pair.Gateway;
        }
    }

    private protected const string Path = "/v1/asr/live";
    private protected const string Start = """{"type":"start","sampleRate":16000}""";
    private protected const string Updated = """{"type":"session.updated","session":{"output_modalities":["text"],"translation":{"language":"zh"}}}""";

    private protected static void AssertLiveDetection(JsonElement session)
    {
        var detection = session.GetProperty("audio").GetProperty("input").GetProperty("turn_detection");
        Assert.Equal("server_vad", detection.GetProperty("type").GetString());
        Assert.Equal(200, detection.GetProperty("silence_duration_ms").GetInt32());
        Assert.Equal(0.6, detection.GetProperty("threshold").GetDouble());
        Assert.False(session.TryGetProperty("turn_detection", out _));
    }

    private protected static void AssertCue(JsonElement frame, string source, string target)
    {
        Assert.True(frame.TryGetProperty("sourceStart", out var a), "Missing current source offset.");
        Assert.True(frame.TryGetProperty("targetStart", out var b), "Missing current translation offset.");
        Assert.Equal(source, frame.GetProperty("text").GetString()?[a.GetInt32()..]);
        Assert.Equal(target, frame.GetProperty("target").GetString()?[b.GetInt32()..]);
    }

    private protected static async Task<WebSocket> ConnectAsync(LiveFactory factory, HttpClient client, string path = Path)
    {
        var ws = factory.Server.CreateWebSocketClient();
        ws.ConfigureRequest = request =>
        {
            request.Headers.Authorization = client.DefaultRequestHeaders.Authorization?.ToString();
            if (client.DefaultRequestHeaders.TryGetValues("X-FT-Speech-Terms", out var terms))
                request.Headers["X-FT-Speech-Terms"] = terms.Single();
        };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        return await ws.ConnectAsync(new Uri("ws://localhost" + path), timeout.Token);
    }

    private protected static async Task<WebSocket> ReadyAsync(LiveFactory factory, HttpClient client, int? expectedRate = null)
    {
        var socket = await ConnectAsync(factory, client);
        await socket.SendTextAsync(Start);
        await ReceiveAsync(factory.UpstreamSocket, "session.update");
        await factory.UpstreamSocket.SendTextAsync(Updated);
        var ready = await ReceiveAsync(socket, "ready");
        if (expectedRate is { } rate) Assert.Equal(rate, ready.GetProperty("charsPerSecond").GetInt32());
        return socket;
    }

    private protected static async Task<JsonElement> ReceiveAsync(WebSocket socket, string type)
    {
        var text = await socket.ReceiveTextAsync().WaitAsync(TimeSpan.FromSeconds(5));
        var result = JsonSerializer.Deserialize<JsonElement>(text);
        Assert.Equal(type, result.GetProperty("type").GetString());
        return result;
    }

    private protected static async Task<JsonElement> CaptionAsync(WebSocket socket, int id, string source, string target, bool final)
    {
        var frame = await ReceiveAsync(socket, "caption");
        Assert.Equal(id, frame.GetProperty("id").GetInt32());
        Assert.Equal(source, frame.GetProperty("text").GetString());
        Assert.Equal(target, frame.GetProperty("target").GetString());
        Assert.Equal(final, frame.GetProperty("final").GetBoolean());
        return frame;
    }

    private protected static async Task<WebSocket> OpenStandardAsync(LiveFactory factory, HttpClient http, WebSocket model)
    {
        var socket = await ConnectAsync(factory, http, "/v1/asr/standard");
        await socket.SendTextAsync("""{"type":"start","sampleRate":16000,"targetLanguage":"zh"}""");
        await ReadStandardActionAsync(model, "run-task");
        await model.SendTextAsync("""{"header":{"event":"task-started"}}""");
        await ReceiveAsync(socket, "ready");
        return socket;
    }

    private protected static async Task ReadStandardActionAsync(WebSocket model, string action)
    {
        using var frame = JsonDocument.Parse(await model.ReceiveTextAsync().WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(action, frame.RootElement.GetProperty("header").GetProperty("action").GetString());
    }

    private protected static async Task<UsageDto> UsageAsync(HttpClient http) =>
        (await http.GetFromJsonAsync<UsageDto>("/api/v1/account/usage"))!;

    private protected static async Task<byte[]> ForwardAsync(WebSocket socket, WebSocket upstream, byte[] pcm)
    {
        await socket.SendBinaryAsync(pcm);
        var frame = await ReceiveAsync(upstream, "input_audio_buffer.append");
        var sent = frame.GetProperty("audio").GetBytesFromBase64();
        Assert.Equal(pcm.Length, sent.Length);
        return sent;
    }

    private protected static async Task FinishLiveAsync(WebSocket socket, WebSocket upstream, int seconds)
    {
        await socket.SendTextAsync("""{"type":"stop"}""");
        await ReceiveAsync(upstream, "session.finish");
        await upstream.SendTextAsync("""{"type":"session.finished"}""");
        if (seconds > 0)
            Assert.Equal(seconds, (await ReceiveAsync(socket, "usage")).GetProperty("seconds").GetInt32());
        await ReceiveAsync(socket, "finished");
    }

    private protected static byte[] Tone(int bass, int voice)
    {
        var pcm = new byte[32000];
        for (var i = 0; i < 16000; i++)
        {
            var phase = 2 * Math.PI * i / 16000;
            var sample = bass * Math.Sin(phase * 80) + voice * Math.Sin(phase * 1200);
            BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(i * 2), (short)sample);
        }
        return pcm;
    }

    private protected static async Task FinishPreviewSessionAsync(WebSocket socket, WebSocket model)
    {
        await socket.SendTextAsync("""{"type":"stop"}""");
        await ReadStandardActionAsync(model, "finish-task");
        await model.SendTextAsync("""{"header":{"event":"task-finished"}}""");
        // 收尾时可有进度和结算回执；不能把多发的字幕当作用量跳过，也不能直接销毁测试连接。
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (true)
        {
            var text = await socket.ReceiveTextAsync().WaitAsync(deadline.Token);
            var type = JsonSerializer.Deserialize<JsonElement>(text).GetProperty("type").GetString();
            if (type == "finished") break;
            Assert.Equal("usage", type);
        }
        await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", deadline.Token);
    }

    private protected static async Task AdvanceAudioAsync(WebSocket socket, WebSocket model)
    {
        for (int i = 0; i < 3; i++)
            await SendSpeechSampleAsync(socket, model);
    }

    private protected static async Task SendSpeechSampleAsync(WebSocket socket, WebSocket model, int bytes = 32000)
    {
        await socket.SendBinaryAsync(new byte[bytes]);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var audio = await model.ReceiveAsync(new ArraySegment<byte>(new byte[32000]), deadline.Token);
        Assert.Equal(WebSocketMessageType.Binary, audio.MessageType);
    }

    private protected static async Task DraftAsync(WebSocket socket, WebSocket model, string text, string target = "")
    {
        await model.SendTextAsync(RecognitionFrame(text));
        await CaptionAsync(socket, 1, text, target, false);
    }

    private protected static string RecognitionFrame(string text, bool final = false) => JsonSerializer.Serialize(new
    {
        header = new { @event = "result-generated" },
        payload = new
        {
            output = new { sentence = new { sentence_id = 1, text, sentence_end = final } },
            usage = final ? new { duration = 8 } : null
        }
    });

    private protected static string ReadPhrase(string body) =>
        JsonSerializer.Deserialize<JsonElement>(body).GetProperty("messages")[0].GetProperty("content").GetString()
        ?? throw new InvalidDataException("Translation text is missing.");

    private protected static HttpResponseMessage PhraseResponse(string translation) =>
        StubUpstreamHandler.Json(JsonSerializer.Serialize(new { choices = new[] { new { message = new { content = translation } } } }));
}
