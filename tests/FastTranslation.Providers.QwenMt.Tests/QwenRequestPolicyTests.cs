using System.Net;
using System.Net.Sockets;
using FastTranslation.Core;
using Xunit;

namespace FastTranslation.Providers.QwenMt.Tests;

public sealed class QwenRequestPolicyTests
{
    [Theory]
    [InlineData(400, "请求被拒绝(400)", "响应异常:请求被拒绝(400):Invalid:bad input")]
    [InlineData(503, "服务端错误(503)", "服务端错误(503):Invalid:bad input")]
    public async Task Only_image_and_ocr_include_upstream_details(int status, string plain, string detailed)
    {
        using var server = new FakeQwenServer { Handler = _ => (status, """{"code":"Invalid","message":"bad input"}""") };
        using var http = new HttpClient();
        using var text = new QwenMtProvider(() => "test-key", new QwenMtOptions { BaseUrl = server.Url }, http);
        using var ocr = new QwenOcrClient(() => "test-key", new QwenOcrOptions { BaseUrl = server.Url }, http);
        using var image = new QwenMtImageTranslator(() => "test-key", new QwenMtImageOptions { BaseUrl = server.Url }, http);

        var translation = await text.TranslateAsync(new("test", "auto", "Chinese", "qwen-mt-flash"), CancellationToken.None);
        var recognition = await ocr.RecognizeAsync(new([1]), CancellationToken.None);
        var picture = await image.TranslateImageAsync(new([1], "auto", "Chinese", ""), CancellationToken.None);

        Assert.Equal(plain, translation.Error?.Message);
        Assert.Equal(detailed, recognition.Error?.Message);
        Assert.Equal(detailed, picture.Error?.Message);
        Assert.Equal(3, server.Bodies.Count);
    }

    [Fact]
    public async Task Ocr_uses_the_same_payload_and_headers_on_retry_but_not_on_the_next_request()
    {
        var operations = new List<string?>();
        using var server = new FakeQwenServer
        {
            Handler = request =>
            {
                operations.Add(request.Headers["X-FT-Request-Id"]);
                return operations.Count == 1
                    ? (429, """{"error":"rate_limited"}""")
                    : (200, """{"output":{"choices":[{"message":{"content":"read"}}]}}""");
            },
        };
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(7) };
        var options = new QwenOcrOptions
        {
            BaseUrl = server.Url,
            ExtraHeaders = new Dictionary<string, string> { ["X-FT-Request-Id"] = "test-operation" },
        };
        using (var gateway = new QwenOcrClient(() => "test-token", options, http))
        {
            Assert.Equal("read", (await gateway.RecognizeAsync(new([1, 2]), CancellationToken.None)).Text);
        }

        using var direct = new QwenOcrClient(() => "test-key", new QwenOcrOptions { BaseUrl = server.Url }, http);
        Assert.Equal("read", (await direct.RecognizeAsync(new([3]), CancellationToken.None)).Text);
        Assert.Equal(["test-operation", "test-operation", null], operations);
        Assert.Equal(["Bearer test-token", "Bearer test-token", "Bearer test-key"], server.AuthHeaders);
        Assert.Equal(server.Bodies[0], server.Bodies[1]);
        Assert.NotEqual(server.Bodies[1], server.Bodies[2]);
        Assert.Equal(TimeSpan.FromSeconds(7), http.Timeout);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Screenshot_requests_still_retry_a_refused_connection_once(bool ocr)
    {
        var handler = new StubHandler(_ => throw new HttpRequestException("refused", new SocketException((int)SocketError.ConnectionRefused)));
        using var http = new HttpClient(handler);
        using var recognition = new QwenOcrClient(() => "test-key", http: http);
        using var image = new QwenMtImageTranslator(() => "test-key", http: http);

        var error = ocr
            ? (await recognition.RecognizeAsync(new([1]), CancellationToken.None)).Error
            : (await image.TranslateImageAsync(new([1], "auto", "Chinese", ""), CancellationToken.None)).Error;

        Assert.Equal(TranslationErrorCode.Network, error?.Code);
        Assert.Equal([HttpMethod.Post, HttpMethod.Post], handler.Methods);
    }

    [Fact]
    public async Task Cancellation_on_rate_limit_stops_before_another_request()
    {
        using var cancellation = new CancellationTokenSource();
        var handler = new StubHandler(_ =>
        {
            cancellation.Cancel();
            return new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        });
        using var http = new HttpClient(handler);
        using var text = new QwenMtProvider(() => "test-key", http: http);

        var result = await text.TranslateAsync(new("test", "auto", "Chinese", "qwen-mt-flash"), cancellation.Token);

        Assert.Equal(TranslationError.Cancelled(), result.Error);
        Assert.Single(handler.Methods);
    }

    [Fact]
    public async Task An_unconfirmed_gateway_receipt_takes_priority_over_the_quota_body()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.TooManyRequests)
        {
            Headers = { { "X-FT-Request-Outcome", "pending" } },
            Content = new StringContent("""{"error":"daily_quota_exhausted"}"""),
        });
        using var http = new HttpClient(handler);
        using var ocr = new QwenOcrClient(() => "test-key", new QwenOcrOptions
        {
            ExtraHeaders = new Dictionary<string, string> { ["X-FT-Request-Id"] = "test-operation" },
        }, http);

        var result = await ocr.RecognizeAsync(new([1]), CancellationToken.None);

        Assert.Equal(TranslationErrorCode.GatewayResultUnavailable, result.Error?.Code);
        Assert.Single(handler.Methods);
    }

    [Fact]
    public async Task A_download_timeout_does_not_repeat_the_image_generation()
    {
        var handler = new StubHandler(request => request.Method == HttpMethod.Post
            ? new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"output":{"image_url":"https://cdn.example.com/result.jpg"}}"""),
            }
            : throw new TaskCanceledException());
        using var http = new HttpClient(handler);
        using var image = new QwenMtImageTranslator(() => "test-key", new QwenMtImageOptions
        {
            ExtraHeaders = new Dictionary<string, string> { ["X-FT-Request-Id"] = "test-operation" },
        }, http);

        var result = await image.TranslateImageAsync(new([1], "auto", "Chinese", ""), CancellationToken.None);

        Assert.Equal(TranslationError.Network("请求超时"), result.Error);
        Assert.Equal([HttpMethod.Post, HttpMethod.Get], handler.Methods);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        internal List<HttpMethod> Methods { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Methods.Add(request.Method);
            return Task.FromResult(respond(request));
        }
    }
}
