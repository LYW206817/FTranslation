using System.Net;
using FastTranslation.Core;
using Xunit;

namespace FastTranslation.Providers.QwenMt.Tests;

public sealed class ScreenshotGatewayTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Lost_response_retries_the_same_operation_without_charging_the_own_key(bool ocr)
    {
        var operation = Guid.NewGuid().ToString("D");
        var headers = new Dictionary<string, string> { ["X-FT-Request-Id"] = operation, ["X-FT-Device"] = "fixture" };
        var handler = new InterruptedHandler();
        using var client = new HttpClient(handler);
        TranslationError? error;
        if (ocr)
        {
            using var gateway = new QwenOcrClient(() => "test-token", new QwenOcrOptions { ExtraHeaders = headers }, client);
            using var provider = new GatewayOcrProvider(
                async (request, ct) => await gateway.RecognizeAsync(request, ct),
                new QwenOcrClient(UnexpectedFallback, http: client));
            error = (await provider.RecognizeAsync(new ImageOcrRequest([1]), CancellationToken.None)).Error;
        }
        else
        {
            using var gateway = new QwenMtImageTranslator(() => "test-token", new QwenMtImageOptions { ExtraHeaders = headers }, client);
            using var provider = new GatewayImageTranslationProvider(
                async (request, ct) => await gateway.TranslateImageAsync(request, ct),
                new QwenMtImageTranslator(UnexpectedFallback, http: client));
            error = (await provider.TranslateImageAsync(
                new ImageTranslationRequest([1], "auto", "Chinese", ""), CancellationToken.None)).Error;
        }

        Assert.Equal(TranslationErrorCode.GatewayResultUnavailable, error?.Code);
        Assert.Equal([operation, operation], handler.Operations);
    }

    [Fact]
    public async Task Downloading_the_translated_image_does_not_forward_the_gateway_credentials()
    {
        using var client = new HttpClient(new ImageHandler());
        using var provider = new QwenMtImageTranslator(() => "test-token", new QwenMtImageOptions
        {
            BaseUrl = "https://example.com/v1/image",
            ExtraHeaders = new Dictionary<string, string> { ["X-FT-Device"] = "fixture", ["X-FT-Request-Id"] = "operation" },
        }, client);

        var result = await provider.TranslateImageAsync(new ImageTranslationRequest([1], "auto", "Chinese", ""), CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.Equal(new byte[] { 1, 2, 3 }, result.JpegBytes);
    }

    private static string UnexpectedFallback() => throw new InvalidOperationException("Unexpected second billing path.");

    private sealed class InterruptedHandler : HttpMessageHandler
    {
        public List<string> Operations { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal("Bearer test-token", request.Headers.Authorization?.ToString());
            Assert.Equal("fixture", Assert.Single(request.Headers.GetValues("X-FT-Device")));
            Operations.Add(Assert.Single(request.Headers.GetValues("X-FT-Request-Id")));
            if (Operations.Count == 1) throw new IOException("Synthetic interruption.");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests));
        }
    }

    private sealed class ImageHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Post)
            {
                Assert.Equal("example.com", request.RequestUri?.Host);
                Assert.Equal("Bearer test-token", request.Headers.Authorization?.ToString());
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"output":{"image_url":"https://cdn.example.com/test.jpg"}}"""),
                });
            }

            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("cdn.example.com", request.RequestUri?.Host);
            Assert.Null(request.Headers.Authorization);
            Assert.False(request.Headers.Contains("X-FT-Request-Id"));
            Assert.False(request.Headers.Contains("X-FT-Device"));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) });
        }
    }
}
