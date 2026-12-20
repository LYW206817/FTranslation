using System.Net;
using System.Net.Sockets;
using System.Text;
using FastTranslation.Core;
using FastTranslation.Providers.QwenMt;
using Xunit;

namespace FastTranslation.Providers.QwenMt.Tests;

/// <summary>本地 HttpListener 上的假上游——不联网,也不需要真 Key。</summary>
public sealed class FakeQwenServer : IDisposable
{
    private const int MaxBindAttempts = 20;
    private readonly HttpListener _listener;
    public Func<HttpListenerRequest, (int status, string body)> Handler = _ =>
        (200, "{\"choices\":[{\"message\":{\"content\":\"你好\"}}]}");
    public List<string> Bodies = new();
    public List<string> AuthHeaders = new();

    public string Url { get; }
    public HttpListenerException? ListenerException { get; private set; }

    public FakeQwenServer(int? firstPort = null)
    {
        (_listener, Url) = StartListener(firstPort);
        _ = Task.Run(async () =>
        {
            while (_listener.IsListening)
            {
                HttpListenerContext ctx;
                try { ctx = await _listener.GetContextAsync(); }
                catch { break; }
                var body = new StreamReader(ctx.Request.InputStream).ReadToEnd();
                lock (Bodies) { Bodies.Add(body); }
                AuthHeaders.Add(ctx.Request.Headers["Authorization"] ?? "");
                var (status, resp) = Handler(ctx.Request);
                var bytes = Encoding.UTF8.GetBytes(resp);
                ctx.Response.StatusCode = status;
                ctx.Response.OutputStream.Write(bytes, 0, bytes.Length);
                ctx.Response.Close();
            }
        });
    }

    public void Dispose() { try { _listener.Stop(); _listener.Close(); } catch { } }

    private (HttpListener Listener, string Url) StartListener(int? firstPort)
    {
        for (var attempt = 0; attempt < MaxBindAttempts; attempt++)
        {
            // v1.5.10：并发测试抢到同一端口时 Start 会关闭监听器，换端口也要换实例。
            var listener = new HttpListener();
            var port = attempt == 0 && firstPort.HasValue ? firstPort.Value : Random.Shared.Next(18500, 20500);
            var candidate = $"http://127.0.0.1:{port}/";
            listener.Prefixes.Add(candidate);
            try
            {
                listener.Start();
                return (listener, candidate + "v1");
            }
            catch (HttpListenerException ex)
            {
                listener.Close();
                ListenerException = ex;
            }
        }

        throw new InvalidOperationException(
            $"Could not bind a local HttpListener port after {MaxBindAttempts} attempts: {ListenerException?.Message}",
            ListenerException);
    }
}

public class QwenMtProviderTests
{
    private static TranslationRequest Request() => new("hello", "auto", "Chinese", "qwen-mt-flash");

    [Fact]
    public async Task Concurrent_test_servers_can_translate_even_when_the_first_port_is_busy()
    {
        using var occupied = new FakeQwenServer();
        using var server = new FakeQwenServer(new Uri(occupied.Url).Port);
        using var provider = new QwenMtProvider(() => "test-key", new QwenMtOptions { BaseUrl = server.Url });

        var result = await provider.TranslateAsync(Request(), CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.Empty(occupied.Bodies);
        Assert.Single(server.Bodies);
    }

    [Fact]
    public async Task Success_ParsesContent()
    {
        using var server = new FakeQwenServer();
        using var provider = new QwenMtProvider(() => "sk-test", new QwenMtOptions { BaseUrl = server.Url });
        var result = await provider.TranslateAsync(Request(), CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.Equal("你好", result.TranslatedText);

        var body = server.Bodies.Single();
        Assert.Contains("\"translation_options\"", body);
        Assert.Contains("\"target_lang\":\"Chinese\"", body);
        Assert.Contains("\"role\":\"user\"", body);
        Assert.Equal("Bearer sk-test", server.AuthHeaders.Single());
    }

    [Fact]
    public async Task Success_ReadsUsageFromTheSameBody()
    {
        using var server = new FakeQwenServer
        {
            Handler = _ => (200, """
                {"choices":[{"message":{"content":"你好"}}],"usage":{"prompt_tokens":56,"completion_tokens":9,"total_tokens":65}}
                """),
        };
        using var provider = new QwenMtProvider(() => "sk-test", new QwenMtOptions { BaseUrl = server.Url });

        var result = await provider.TranslateAsync(Request(), CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.Equal(56, result.Usage?.InputTokens);
        Assert.Equal(9, result.Usage?.OutputTokens);
        Assert.Equal(65, result.Usage?.TotalTokens);
    }

    [Fact]
    public async Task Success_WithoutUsageLeavesItNull()
    {
        using var server = new FakeQwenServer();
        using var provider = new QwenMtProvider(() => "sk-test", new QwenMtOptions { BaseUrl = server.Url });

        var result = await provider.TranslateAsync(Request(), CancellationToken.None);

        // null 表示“未知”;报 0 会悄悄宣称这次请求免费。
        Assert.Null(result.Usage);
    }

    [Fact]
    public async Task Failure_CarriesNoUsage()
    {
        using var server = new FakeQwenServer
        {
            Handler = _ => (500, "{\"error\":{\"message\":\"boom\"}}"),
        };
        using var provider = new QwenMtProvider(() => "sk-bad", new QwenMtOptions { BaseUrl = server.Url });

        var result = await provider.TranslateAsync(Request(), CancellationToken.None);

        Assert.Equal(TranslationErrorCode.ServerError, result.Error?.Code);
        Assert.Null(result.Usage);
    }

    [Fact]
    public async Task Unauthorized_MapsToAuthentication()
    {
        using var server = new FakeQwenServer
        {
            Handler = _ => (401, "{\"error\":{\"message\":\"bad key\"}}"),
        };
        using var provider = new QwenMtProvider(() => "sk-bad", new QwenMtOptions { BaseUrl = server.Url });
        var result = await provider.TranslateAsync(Request(), CancellationToken.None);
        Assert.Equal(TranslationErrorCode.Authentication, result.Error?.Code);
    }

    [Fact]
    public async Task RateLimited_Retries_ThenSucceeds()
    {
        var calls = 0;
        using var server = new FakeQwenServer
        {
            Handler = _ => Interlocked.Increment(ref calls) == 1
                ? (429, "{}")
                : (200, "{\"choices\":[{\"message\":{\"content\":\"ok\"}}]}"),
        };
        using var provider = new QwenMtProvider(() => "sk", new QwenMtOptions { BaseUrl = server.Url });
        var result = await provider.TranslateAsync(Request(), CancellationToken.None);
        Assert.True(result.Succeeded);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task MalformedSuccessBody_MapsToInvalidResponse()
    {
        using var server = new FakeQwenServer { Handler = _ => (200, "{\"choices\":[]}") };
        using var provider = new QwenMtProvider(() => "sk", new QwenMtOptions { BaseUrl = server.Url });
        var result = await provider.TranslateAsync(Request(), CancellationToken.None);
        Assert.Equal(TranslationErrorCode.InvalidResponse, result.Error?.Code);
    }

    [Fact]
    public async Task MissingKey_FailsImmediately()
    {
        using var provider = new QwenMtProvider(() => null);
        var result = await provider.TranslateAsync(Request(), CancellationToken.None);
        Assert.Equal(TranslationErrorCode.Authentication, result.Error?.Code);
    }

    [Fact]
    public async Task TooLong_NeverCallsNetwork()
    {
        using var server = new FakeQwenServer();
        using var provider = new QwenMtProvider(() => "sk", new QwenMtOptions { BaseUrl = server.Url });
        var result = await provider.TranslateAsync(
            new TranslationRequest(new string('x', 5001), "auto", "Chinese", "qwen-mt-flash"),
            CancellationToken.None);
        Assert.Equal(TranslationErrorCode.ContentTooLong, result.Error?.Code);
        Assert.Empty(server.Bodies);
    }
[Fact]
    public async Task GatewayQuotaRefusal_MapsToQuotaExhaustedWithoutRetry()
    {
        var calls = 0;
        using var server = new FakeQwenServer
        {
            Handler = _ =>
            {
                Interlocked.Increment(ref calls);
                return (429, "{\"error\":\"monthly_quota_exhausted\"}");
            },
        };
        using var provider = new QwenMtProvider(() => "token", new QwenMtOptions { BaseUrl = server.Url });

        var result = await provider.TranslateAsync(Request(), CancellationToken.None);

        // 额度用尽是"换个 Key 就行"，不是"稍后再试"，所以不能走 429 的重试分支
        Assert.Equal(TranslationErrorCode.QuotaExhausted, result.Error?.Code);
        Assert.Equal("本月额度已用完", result.Error?.Message);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task DashScopeQuotaExhaustion_IsNotMistakenForRateLimiting()
    {
        // v75: 直连 DashScope 时余额耗尽也回 429，但 error 是对象不是字符串。
        // 以前只认字符串形状，线上表现为整份文档 63% 的段"失败"并被无意义重试。
        var calls = 0;
        using var server = new FakeQwenServer
        {
            Handler = _ =>
            {
                Interlocked.Increment(ref calls);
                return (429, """
                    {"error":{"message":"You exceeded your current quota.","type":"insufficient_quota","param":null,"code":"insufficient_quota"},"request_id":"abc"}
                    """);
            },
        };
        using var provider = new QwenMtProvider(() => "token", new QwenMtOptions { BaseUrl = server.Url });

        var result = await provider.TranslateAsync(Request(), CancellationToken.None);

        Assert.Equal(TranslationErrorCode.QuotaExhausted, result.Error?.Code);
        Assert.Equal("API Key 的额度或余额不足", result.Error?.Message);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task Workload_is_per_operation_and_never_sent_to_the_direct_provider()
    {
        var seen = new List<string?>();
        using var server = new FakeQwenServer
        {
            Handler = ctx =>
            {
                seen.Add(ctx.Headers["X-FT-Workload"]);
                return (200, """{"choices":[{"message":{"content":"ok"}}]}""");
            }
        };
        using var http = new HttpClient();
        using var gateway = new QwenMtProvider(() => "token", new QwenMtOptions
        {
            BaseUrl = server.Url,
            ExtraHeaders = new Dictionary<string, string> { ["X-FT-Request-Id"] = Guid.NewGuid().ToString("D") }
        }, http);
        using var direct = new QwenMtProvider(() => "token", new QwenMtOptions { BaseUrl = server.Url }, http);
        var document = Request() with { Workload = TranslationWorkload.Document };
        var screenshot = Request() with { Workload = TranslationWorkload.Screenshot };
        foreach (var request in new[] { document, screenshot, Request() })
            Assert.True((await gateway.TranslateAsync(request, CancellationToken.None)).Succeeded);
        Assert.True((await direct.TranslateAsync(document, CancellationToken.None)).Succeeded);
        Assert.True((await direct.TranslateAsync(screenshot, CancellationToken.None)).Succeeded);
        Assert.Equal(["document", "screenshot", null, null, null], seen);
        Assert.All(server.Bodies, body => Assert.DoesNotContain("workload", body, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ExtraHeaders_AreAddedToTheRequest()
    {
        string? seen = null;
        using var server = new FakeQwenServer
        {
            Handler = ctx =>
            {
                seen = ctx.Headers["X-FT-Device"];
                return (200, "{\"choices\":[{\"message\":{\"content\":\"ok\"}}]}");
            },
        };
        using var provider = new QwenMtProvider(
            () => "token",
            new QwenMtOptions
            {
                BaseUrl = server.Url,
                ExtraHeaders = new Dictionary<string, string> { ["X-FT-Device"] = "fp-1" },
            });

        var result = await provider.TranslateAsync(Request(), CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.Equal("fp-1", seen);
    }

    /// <summary>统计发送次数并按给定异常失败；用来分辨"重试了一次"和"一次就放弃"。</summary>
    private sealed class FailingHandler(Func<Exception> fail) : HttpMessageHandler
    {
        public int Sends { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Sends++;
            throw fail();
        }
    }

    [Fact]
    public async Task ConnectionRefused_IsNotRetried()
    {
        // Windows 上连一个没人监听的端口最快也要几百毫秒（带过滤驱动的机器上要两秒），
        // 而"积极拒绝"重试一次结果一模一样，纯粹让用户多等一轮
        var handler = new FailingHandler(() => new HttpRequestException("refused", new SocketException((int)SocketError.ConnectionRefused)));
        using var http = new HttpClient(handler);
        using var provider = new QwenMtProvider(() => "k", new QwenMtOptions { BaseUrl = "http://127.0.0.1:9/v1" }, http);

        var result = await provider.TranslateAsync(new TranslationRequest("hi", "auto", "zh", "qwen-mt-flash"), CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal(TranslationErrorCode.Network, result.Error?.Code);
        Assert.Equal(1, handler.Sends);
    }

    [Fact]
    public async Task ConnectionReset_IsStillRetriedOnce()
    {
        // 连接被重置可能是瞬时的，这种才值得再试一次
        var handler = new FailingHandler(() => new HttpRequestException("reset", new SocketException((int)SocketError.ConnectionReset)));
        using var http = new HttpClient(handler);
        using var provider = new QwenMtProvider(() => "k", new QwenMtOptions { BaseUrl = "http://127.0.0.1:9/v1" }, http);

        var result = await provider.TranslateAsync(new TranslationRequest("hi", "auto", "zh", "qwen-mt-flash"), CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal(2, handler.Sends);
    }

    [Fact]
    public async Task InjectedHttpClient_KeepsItsOwnTimeout()
    {
        // HttpClient 发过请求之后再改 Timeout 会抛 InvalidOperationException；网关那条链路每个
        // 请求都新建一个 provider 并复用同一个 HttpClient，原先就是在这里静默炸掉、让网关永远
        // 只被问一次
        var handler = new FailingHandler(() => new HttpRequestException("boom"));
        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(7) };
        await Assert.ThrowsAsync<HttpRequestException>(() => http.GetAsync("http://127.0.0.1:9/"));

        using var provider = new QwenMtProvider(() => "k", new QwenMtOptions { TimeoutSeconds = 45 }, http);

        Assert.Equal(TimeSpan.FromSeconds(7), http.Timeout);
    }
}
