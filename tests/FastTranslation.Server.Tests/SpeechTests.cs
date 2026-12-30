using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text;
using FastTranslation.Server.Api;
using FastTranslation.Server.Auth;
using FastTranslation.Server.Domain;
using FastTranslation.Server.Gateway;
using FastTranslation.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using System.Threading.Channels;
using Xunit;

namespace FastTranslation.Server.Tests;

/// <summary>开语音、用假上游替换 DashScope 连接的测试工厂。</summary>
public class SpeechGatewayFactory : GatewayFactory
{
    internal virtual bool UseSeededSpeechAccount => false;

    /// <summary>禁用语音的单测把它关掉,验证 503 speech_disabled 而不是 400。</summary>
    protected virtual bool SpeechEnabled => true;

    /// <summary>额度测试把它调大,让一次预检就超月配额,不必真烧 5 万字符。</summary>
    protected virtual int QuotaCharsPerSecond => 20;

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Server:Gateway:Speech:Enabled"] = SpeechEnabled ? "true" : "false",
            ["Server:Gateway:Speech:WsUrl"] = "ws://speech.test/asr",
            ["Server:Gateway:Speech:Model"] = "qwen-audio-3.1-asr-flash-streaming",
            ["Server:Gateway:Speech:QuotaCharsPerSecond"] = QuotaCharsPerSecond.ToString(),
            ["Server:Gateway:Speech:DailyBudgetMicros"] = "2000000",
        }));
    }
}

public sealed class HugeQuotaSpeechFactory : SpeechGatewayFactory
{
    // Free 日配额 2,000、Light 月配额 50,000;10 秒 × 60,000 = 600,000,一次预检就爆。
    protected override int QuotaCharsPerSecond => 60_000;
}

public sealed class DisabledSpeechFactory : SpeechGatewayFactory
{
    protected override bool SpeechEnabled => false;
}

/// <summary>默认配置的契约：生产不显式覆盖时必须按 50 字符/秒记，客户端镜像同值。</summary>
public sealed class SpeechOptionsTests
{
    [Fact]
    public void Default_quota_rate_is_fifty_chars_per_second() =>
        Assert.Equal(50, new SpeechOptions().QuotaCharsPerSecond);
}

public class SpeechEndpointTests : IClassFixture<SpeechGatewayFactory>, IClassFixture<HugeQuotaSpeechFactory>
{
    private readonly SpeechGatewayFactory _factory;
    private readonly HugeQuotaSpeechFactory _hugeQuota;

    public SpeechEndpointTests(SpeechGatewayFactory factory, HugeQuotaSpeechFactory hugeQuota)
    {
        _factory = factory;
        _hugeQuota = hugeQuota;
    }

    // 仅同传用例复用合成密码的散列。每次仍新建独立账号、设备和会话，走真实签发、鉴权与套餐变更。
    private static readonly Lazy<string> FixturePassword = new(() => PasswordHasher.Hash("password123"));

    private static AuthResponse SeedSpeechAccount(IServiceProvider services, string email)
    {
        var store = services.GetRequiredService<AccountStore>();
        var user = store.CreateUser(email, FixturePassword.Value, PlanTier.Free);
        var device = store.RegisterDevice(user.Id, $"fp-{Guid.NewGuid():N}", "test-pc");
        var response = AuthEndpoints.IssueTokens(store, services.GetRequiredService<TokenService>(),
            services.GetRequiredService<ServerOptions>(), services.GetRequiredService<ServerDatabase>(),
            user, Assert.IsType<DeviceRecord>(device.Device));
        return Assert.IsType<AuthResponse>(Assert.IsAssignableFrom<IValueHttpResult>(response).Value);
    }

    internal static async Task<HttpClient> SignedInAsync(WebApplicationFactory<Program> factory, PlanTier plan)
    {
        var client = factory.CreateClient();
        var email = $"speech-{Guid.NewGuid():N}@example.com";
        AuthResponse auth;
        if (factory is SpeechGatewayFactory { UseSeededSpeechAccount: true })
        {
            auth = SeedSpeechAccount(factory.Services, email);
        }
        else
        {
            using var register = await client.PostAsJsonAsync("/api/v1/auth/register",
                new RegisterRequest(email, "password123", null, "fp-" + Guid.NewGuid().ToString("N"), "test-pc"));
            register.EnsureSuccessStatusCode();
            auth = (await register.Content.ReadFromJsonAsync<AuthResponse>())!;
        }
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);

        if (plan != PlanTier.Free)
        {
            using var upgrade = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/admin/accounts/{email}/plan")
            {
                Content = JsonContent.Create(new PlanChangeRequest(Plans.ToWire(plan), null)),
            };
            upgrade.Headers.Add(AdminEndpoints.HeaderName, ServerFactory.AdminToken);
            (await client.SendAsync(upgrade)).EnsureSuccessStatusCode();
        }
        return client;
    }

    [Fact]
    public async Task Asr_requires_authentication()
    {
        var response = await _factory.CreateClient().GetAsync("/v1/asr");
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Live_translation_requires_authentication_even_when_disabled()
    {
        using var client = _factory.CreateClient();
        using var response = await client.GetAsync("/v1/asr/live");
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Live_translation_is_opt_in_and_never_falls_back_to_recognition()
    {
        using var client = await SignedInAsync(_factory, PlanTier.Free);
        using var response = await client.GetAsync("/v1/asr/live");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Contains("live_translation_disabled", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Asr_returns_503_when_speech_disabled()
    {
        using var disabled = new DisabledSpeechFactory();
        var client = await SignedInAsync(disabled, PlanTier.Free);

        var response = await client.GetAsync("/v1/asr");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Contains("speech_disabled", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Asr_refuses_when_quota_is_spent()
    {
        // 预检按最小会话(MinSeconds×QuotaCharsPerSecond)折算,600,000 字符直接超过月配额。
        var client = await SignedInAsync(_hugeQuota, PlanTier.Free);

        var response = await client.GetAsync("/v1/asr");

        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
        var reason = Assert.Single(response.Headers.GetValues("X-FT-Quota-Reason"));
        Assert.Contains("quota_exhausted", reason);
        Assert.Contains(reason, await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Asr_admits_a_session_when_only_the_shortest_billable_is_left()
    {
        // v98: 最短计费 10 秒 → 5 秒,预检门槛从 200 字符降到 100 字符。
        // 免费档日额度 2,000 先烧掉 1,850 只剩 150:按旧的 200 门槛必须 429,按 5 秒门槛必须放行。
        // 闸门全过但请求没带 WS 升级头,端点收在 400——用 400/429 之差断言「预检放行了」。
        var client = await SignedInAsync(_factory, PlanTier.Free);
        var burn = await client.PostAsJsonAsync("/v1/chat/completions", new
        {
            model = "qwen-mt-flash",
            messages = new[] { new { role = "user", content = new string('a', 1_850) } },
            translation_options = new { source_lang = "en", target_lang = "zh" },
        });
        burn.EnsureSuccessStatusCode();

        var response = await client.GetAsync("/v1/asr");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Asr_returns_429_when_the_account_already_has_a_session()
    {
        // 并发闸门是单例,测试可以先替这个账号占住唯一的名额,再打端点看它 429。
        var client = _factory.CreateClient();
        var email = $"speech-busy-{Guid.NewGuid():N}@example.com";
        var register = await client.PostAsJsonAsync("/api/v1/auth/register",
            new RegisterRequest(email, "password123", null, "fp-" + Guid.NewGuid().ToString("N"), "test-pc"));
        register.EnsureSuccessStatusCode();
        var auth = (await register.Content.ReadFromJsonAsync<AuthResponse>())!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);

        var store = _factory.Services.GetRequiredService<AccountStore>();
        var user = store.FindUserByEmail(email)!;
        var sessions = _factory.Services.GetRequiredService<GatewayRequestCapacity>().Speech;
        Assert.Equal(PoolAdmission.Entered, sessions.TryEnter(user.Id));
        try
        {
            var busy = await client.GetAsync("/v1/asr");
            Assert.Equal(HttpStatusCode.TooManyRequests, busy.StatusCode);
            Assert.Contains("speech_busy", await busy.Content.ReadAsStringAsync());
        }
        finally
        {
            sessions.Exit(user.Id);
        }

        // 名额放回去之后,同一账号能过闸门(非 WS 请求收在 400)。
        var released = await client.GetAsync("/v1/asr");
        Assert.Equal(HttpStatusCode.BadRequest, released.StatusCode);
    }
}

/// <summary>测试侧的假 socket 收发帮手;收到非文本帧直接失败。</summary>
internal static class SpeechSocketExtensions
{
    private static readonly TimeSpan FrameTimeout = TimeSpan.FromSeconds(10);

    public static Task SendTextAsync(this WebSocket socket, string text) =>
        socket.SendTextFragmentAsync(text, endOfMessage: true);

    public static Task SendBinaryAsync(this WebSocket socket, byte[] payload) =>
        SendFrameAsync(socket, payload, WebSocketMessageType.Binary, endOfMessage: true);

    public static Task SendTextFragmentAsync(this WebSocket socket, string text, bool endOfMessage) =>
        SendFrameAsync(socket, Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, endOfMessage);

    public static async Task<string> ReceiveTextAsync(this WebSocket socket)
    {
        // v249：直接返回已释放的超时源的令牌会撤掉计时器；必须覆盖整个异步收发过程。
        using var timeout = new CancellationTokenSource(FrameTimeout);
        var buffer = new byte[64 * 1024];
        var received = await socket.ReceiveAsync(buffer, timeout.Token);
        Assert.Equal(WebSocketMessageType.Text, received.MessageType);
        return Encoding.UTF8.GetString(buffer, 0, received.Count);
    }

    private static async Task SendFrameAsync(WebSocket socket, byte[] payload, WebSocketMessageType type, bool endOfMessage)
    {
        using var timeout = new CancellationTokenSource(FrameTimeout);
        await socket.SendAsync(payload, type, endOfMessage, timeout.Token);
    }
}

/// <summary>内存里的 WebSocket 假对端:SendAsync 把帧塞进对端的接收队列,ReceiveAsync 读自己的。
/// RelayAsync 的两个泵只依赖 WebSocket 抽象,所以真客户端可以换成这一对;Abort 会把对端的
/// 接收队列一起收掉,模拟真实的连接骤断。</summary>
public sealed class FakeWebSocket : WebSocket
{
    private readonly Channel<(byte[] Payload, WebSocketMessageType Type, bool EndOfMessage)> _incoming =
        Channel.CreateUnbounded<(byte[], WebSocketMessageType, bool)>();
    private FakeWebSocket _peer = null!;
    private WebSocketState _state = WebSocketState.Open;

    private FakeWebSocket()
    {
    }

    public static (FakeWebSocket TestSide, FakeWebSocket RelaySide) CreatePair()
    {
        var testSide = new FakeWebSocket();
        var relaySide = new FakeWebSocket();
        testSide._peer = relaySide;
        relaySide._peer = testSide;
        return (testSide, relaySide);
    }

    public override WebSocketState State => _state;

    public override string? SubProtocol => null;

    public override WebSocketCloseStatus? CloseStatus => null;

    public override string? CloseStatusDescription => null;

    public override async Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType,
        bool endOfMessage, CancellationToken cancellationToken)
    {
        if (_state != WebSocketState.Open)
        {
            throw new WebSocketException(WebSocketError.InvalidState);
        }
        var copy = new byte[buffer.Count];
        Array.Copy(buffer.Array!, buffer.Offset, copy, 0, buffer.Count);
        try
        {
            await _peer._incoming.Writer.WriteAsync((copy, messageType, endOfMessage), cancellationToken);
        }
        catch (ChannelClosedException)
        {
            throw new WebSocketException(WebSocketError.InvalidState);
        }
    }

    public override async Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer,
        CancellationToken cancellationToken)
    {
        (byte[] Payload, WebSocketMessageType Type, bool EndOfMessage) frame;
        try
        {
            frame = await _incoming.Reader.ReadAsync(cancellationToken);
        }
        catch (ChannelClosedException)
        {
            // 对端 Abort 掉了:模拟底层连接骤断,让泵收到和真 WebSocket 一样的异常。
            throw new WebSocketException(WebSocketError.ConnectionClosedPrematurely);
        }
        if (frame.Type == WebSocketMessageType.Close)
        {
            _state = WebSocketState.CloseReceived;
        }
        var count = Math.Min(frame.Payload.Length, buffer.Count);
        if (count > 0)
        {
            // 增量接收会从上一个分片末尾写起，测试替身也必须遵守 ArraySegment 的偏移。
            frame.Payload.AsSpan(0, count).CopyTo(buffer.AsSpan());
        }
        return new WebSocketReceiveResult(count, frame.Type, frame.EndOfMessage);
    }

    public override async Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription,
        CancellationToken cancellationToken)
    {
        if (_state != WebSocketState.Open)
        {
            return;
        }
        _state = WebSocketState.CloseSent;
        await _peer._incoming.Writer.WriteAsync(([], WebSocketMessageType.Close, true), cancellationToken);
    }

    public override async Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription,
        CancellationToken cancellationToken)
    {
        _state = WebSocketState.CloseSent;
        await _peer._incoming.Writer.WriteAsync(([], WebSocketMessageType.Close, true), cancellationToken);
    }

    public override void Abort()
    {
        // 骤断两端都收:relay 正 ReadAsync 的那一头拿到 ChannelClosedException → WebSocketException。
        _state = WebSocketState.Aborted;
        _incoming.Writer.TryComplete();
        _peer._incoming.Writer.TryComplete();
    }

    public override void Dispose()
    {
        _incoming.Writer.TryComplete();
    }
}

/// <summary>通过内存 WebSocket 驱动旧版识别中继，核对转发、收尾与真实 SQLite 记账。</summary>
public sealed class DashScopeSpeechRelayTests
{
    private const string AsrModel = "qwen-audio-3.1-asr-flash-streaming";
    private const string StartFrame = """{"type":"start","sampleRate":16000}""";

    [Fact]
    public async Task Session_timeout_tells_the_client_why_it_stopped()
    {
        await using var session = new RelaySession(sessionSeconds: 1);
        await session.Client.SendTextAsync(StartFrame);
        await session.Upstream.ReceiveTextAsync();   // run-task

        var error = await session.Client.ReceiveTextAsync();
        Assert.Contains("\"code\":\"session_timeout\"", error);
        Assert.Contains("时长上限", error);

        await session.Completion;
    }

    [Fact]
    public async Task Stop_waits_for_tail_and_bills_repeated_cumulative_usage_once()
    {
        await using var session = new RelaySession();
        await session.Client.SendTextAsync(StartFrame);
        var start = await session.Upstream.ReceiveTextAsync();
        Assert.Contains("\"action\":\"run-task\"", start);

        const string usage = """
            {"header":{"event":"result-generated"},"payload":{"usage":{"duration":12,"input_tokens":96,"output_tokens":17}}}
            """;
        await session.Upstream.SendTextAsync(usage);
        Assert.Contains("\"seconds\":12", await session.Client.ReceiveTextAsync());
        Assert.Equal(240, session.MonthlyChars);

        await session.Client.SendTextAsync("""{"type":"stop"}""");
        var finish = await session.Upstream.ReceiveTextAsync();
        Assert.Contains("\"action\":\"finish-task\"", finish);
        using var runTask = System.Text.Json.JsonDocument.Parse(start);
        using var finishTask = System.Text.Json.JsonDocument.Parse(finish);
        Assert.Equal(runTask.RootElement.GetProperty("header").GetProperty("task_id").GetString(),
            finishTask.RootElement.GetProperty("header").GetProperty("task_id").GetString());

        // 上游在收尾时可能重放前一帧，再给出最后一段的累计值；分别按增量结算，不能重扣整场。
        await session.Upstream.SendTextAsync(usage);
        await session.Upstream.SendTextAsync("""
            {"header":{"event":"result-generated"},"payload":{"usage":{"duration":15,"input_tokens":144,"output_tokens":21}}}
            """);
        await session.Upstream.SendTextAsync("""{"header":{"event":"task-finished"}}""");
        var result = await session.Completion;

        Assert.Equal(15.0, result.DurationSeconds);
        Assert.Equal(300, result.QuotaChars);
        Assert.Equal(result.QuotaChars, session.MonthlyChars);
        Assert.Equal(Pricing.TextCostMicros(AsrModel, 96, 17) + Pricing.TextCostMicros(AsrModel, 48, 4),
            result.CostMicros);
        Assert.Equal(result.CostMicros, session.Store.ReadTodayCostMicros(GatewayBuckets.FreeSpeech));
    }

    [Fact]
    public async Task Records_usage_even_when_client_disconnects()
    {
        await using var session = new RelaySession();
        // 客户端发 start → relay 向上游发 run-task(带模型与采样率)。
        // v81:客户端只报采样率,不再把「翻译目标语言」当识别语种提示发过去。
        await session.Client.SendTextAsync(StartFrame);
        var runTask = await session.Upstream.ReceiveTextAsync();
        Assert.Contains("\"action\":\"run-task\"", runTask);
        Assert.Contains(AsrModel, runTask);
        Assert.Contains("\"sample_rate\":16000", runTask);
        Assert.DoesNotContain("language_hints", runTask);
        Assert.DoesNotContain("max_sentence_silence", runTask);

        // 上游回 task-started → relay 给客户端 ready。
        await session.Upstream.SendTextAsync("{\"header\":{\"event\":\"task-started\"},\"payload\":{}}");
        Assert.Equal("{\"type\":\"ready\"}", await session.Client.ReceiveTextAsync());

        // 音频原样透传。
        await session.Client.SendBinaryAsync(new byte[3200]);
        var buffer = new byte[65536];
        using var audioTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var audio = await session.Upstream.ReceiveAsync(buffer, audioTimeout.Token);
        Assert.Equal(3200, audio.Count);
        Assert.Equal(WebSocketMessageType.Binary, audio.MessageType);

        // 终稿 + 用量(会话累计,只在 result-generated 上)。
        await session.Upstream.SendTextAsync(
            "{\"header\":{\"event\":\"result-generated\"},\"payload\":{\"output\":{\"sentence\":"
            + "{\"sentence_id\":3,\"text\":\"你好,世界。\",\"sentence_end\":true}},"
            + "\"usage\":{\"duration\":7,\"input_tokens\":96,\"output_tokens\":17}}}");
        Assert.Contains("\"final\":true", await session.Client.ReceiveTextAsync());
        Assert.Contains("\"seconds\":7", await session.Client.ReceiveTextAsync());

        // 客户端不发 stop 直接消失:relay 必须补发 finish-task 并按见过的用量记账。
        session.Client.Abort();
        var finishTask = await session.Upstream.ReceiveTextAsync();
        Assert.Contains("\"action\":\"finish-task\"", finishTask);

        var result = await session.Completion;
        Assert.True(result.Recorded);
        // duration=7 秒不足 MinSeconds=10,按 10 起算:10 × 20 = 200 字符。
        Assert.Equal(200, result.QuotaChars);
        Assert.Equal(Pricing.TextCostMicros(AsrModel, 96, 17), result.CostMicros);
        Assert.Equal(7.0, result.DurationSeconds);
        Assert.Equal(result.CostMicros, session.Store.ReadTodayCostMicros(GatewayBuckets.FreeSpeech));
        // 语音的账只落语音桶，不会串到文本的两个桶里。
        Assert.Equal(0L, session.Store.ReadTodayCostMicros(GatewayBuckets.Free));
        Assert.Equal(0L, session.Store.ReadTodayCostMicros(GatewayBuckets.Paid));
        Assert.Equal(200, session.MonthlyChars);
    }

    /// <summary>v81：未收到用量也要按墙钟记账，否则接通后立刻断线就能绕过额度。</summary>
    [Fact]
    public async Task Bills_wall_clock_when_upstream_never_reports_usage()
    {
        await using var session = new RelaySession(minSeconds: 1);
        await session.Client.SendTextAsync(StartFrame);
        Assert.Contains("\"action\":\"run-task\"", await session.Upstream.ReceiveTextAsync());

        // 不推音频、上游也不回 usage：直接砍掉客户端，看是否照样记账。
        session.Client.Abort();
        Assert.Contains("\"action\":\"finish-task\"", await session.Upstream.ReceiveTextAsync());

        var result = await session.Completion;
        Assert.True(result.Recorded);
        // 墙钟至少有 1 秒(MinSeconds=1 → 20 字符),拿到上限 600 秒为止;不赌精确值,只赌「确实记了账」。
        Assert.InRange(result.QuotaChars, 20, 600 * 20);
        Assert.Equal(result.QuotaChars, session.MonthlyChars);
        Assert.Equal(0, result.CostMicros); // 没收到 token 数,成本按 0 记
    }

    /// <summary>v82：长句终稿可能跨帧，必须等整条消息到齐。</summary>
    [Fact]
    public async Task Assembles_json_split_across_text_frames()
    {
        await using var session = new RelaySession();
        await session.Client.SendTextAsync(StartFrame);
        await session.Upstream.ReceiveTextAsync();

        const string payload = "{\"header\":{\"event\":\"result-generated\"},\"payload\":{\"output\":{\"sentence\":"
            + "{\"sentence_id\":9,\"text\":\"跨帧的终稿。\",\"sentence_end\":true}},"
            + "\"usage\":{\"duration\":3,\"input_tokens\":40,\"output_tokens\":12}}}";
        var half = payload.Length / 2;
        await session.Upstream.SendTextFragmentAsync(payload[..half], endOfMessage: false);
        await session.Upstream.SendTextFragmentAsync(payload[half..], endOfMessage: true);

        var frame = await session.Client.ReceiveTextAsync();
        Assert.Contains("\"id\":9", frame);
        Assert.Contains("\"final\":true", frame);
        // 能解析出 id 与 final 就证明拼起来的 JSON 完整;文本字段被 System.Text.Json 转义成 \uXXXX,
        // 因此不再断言中文原文(转义形式与 .NET 版本相关,断言它只会让测试变脆)。

        session.Client.Abort();
        await session.Upstream.ReceiveTextAsync();
        var result = await session.Completion;
        Assert.True(result.Recorded);
        // duration=3 秒不足 MinSeconds=10,按 10 起算:10 × 20 = 200 字符
        Assert.Equal(200, result.QuotaChars);
    }

    /// <summary>v127：非整数采样率只判无效，不能让中继抛 500。</summary>
    [Fact]
    public async Task Malformed_start_frame_does_not_crash_the_relay()
    {
        await using var session = new RelaySession();
        await session.Client.SendTextAsync("{\"type\":\"start\",\"sampleRate\":1.5}");
        session.Client.Abort();

        var result = await session.Completion;
        Assert.False(session.HasConnected);
        // 一条 usage 都没收到也按墙钟记最低计费，证明坏帧之后收尾路径仍然正常。
        Assert.True(result.Recorded);
    }

    // 每个用例各用独立数据库和连接，断言失败时也要先让中继退出，不能在写账过程中回收测试库。
    private sealed class RelaySession : IAsyncDisposable
    {
        private readonly string _path = Path.Combine(Path.GetTempPath(), "ft-speech-tests", Guid.NewGuid().ToString("N") + ".db");
        private readonly Guid _userId;
        private readonly Guid _deviceId;

        internal RelaySession(int sessionSeconds = 600, int minSeconds = 10)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path) ?? throw new InvalidOperationException("Missing test directory."));
            var database = new ServerDatabase(_path);
            database.Initialize();
            Store = new AccountStore(database);
            _userId = Store.CreateUser("speech-qa@example.com", "hash", PlanTier.Free).Id;
            _deviceId = Store.RegisterDevice(_userId, "fp-relay", "test-pc").Device?.Id
                ?? throw new InvalidOperationException("Failed to register test device.");
            (Client, var relayClient) = FakeWebSocket.CreatePair();
            (Upstream, var relayUpstream) = FakeWebSocket.CreatePair();
            var options = new SpeechOptions
            {
                Enabled = true,
                WsUrl = "ws://speech.example.com/asr",
                Model = AsrModel,
                QuotaCharsPerSecond = 20,
                MinSeconds = minSeconds,
            };
            var gateway = new DashScopeSpeechGateway(options, "test-key", _ =>
            {
                HasConnected = true;
                return Task.FromResult<WebSocket>(relayUpstream);
            });
            Completion = gateway.RelayAsync(relayClient, _userId, _deviceId, Store, database,
                sessionSeconds, null, GatewayBuckets.FreeSpeech, CancellationToken.None);
        }

        internal FakeWebSocket Client { get; }
        internal FakeWebSocket Upstream { get; }
        internal AccountStore Store { get; }
        internal Task<SpeechRelayResult> Completion { get; }
        internal long MonthlyChars => Store.ReadUsage(_userId, _deviceId).MonthlyChars;
        internal bool HasConnected { get; private set; }

        public async ValueTask DisposeAsync()
        {
            Client.Abort();
            Upstream.Abort();
            try { await Completion; }
            finally { TestDatabase.Cleanup(_path); }
        }
    }
}
