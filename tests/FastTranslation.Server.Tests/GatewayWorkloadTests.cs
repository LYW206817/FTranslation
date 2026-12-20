using System.Net;
using System.Net.Http.Json;
using FastTranslation.Server.Api;
using FastTranslation.Server.Domain;
using FastTranslation.Server.Gateway;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace FastTranslation.Server.Tests;

public sealed class GatewayWorkloadTests
{
    private const string Header = "X-FT-Workload";
    private const string Chat = "/v1/chat/completions";
    private const string Pixel = "data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAIAAACQd1PeAAAADElEQVR4nGNIN9kBAAJZAVQiG9q1AAAAAElFTkSuQmCC";

    [Fact]
    public async Task One_account_can_translate_text_a_screenshot_and_four_document_segments_at_once()
    {
        using var server = new GatewayFactory();
        using var user = await SpeechEndpointTests.SignedInAsync(server, PlanTier.Light);
        await using var hold = new Hold(server);
        await hold.StartAsync(user, Chat);
        await hold.StartAsync(user, "/v1/image");
        await hold.StartAsync(user, "/v1/ocr");
        for (var i = 0; i < 4; i++) await hold.StartAsync(user, Chat, "document");

        await RefusedAsync(user, Chat);
        await RefusedAsync(user, Chat, "document");
        await RefusedAsync(user, Chat, "screenshot");
        Assert.Equal(7, server.Upstream.Calls.Count);
        await hold.CompleteAsync();
        using var next = await SendAsync(user, Chat, "document");
        next.EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task Screenshot_text_shares_image_and_ocr_capacity_but_not_selection_capacity()
    {
        using var server = new GatewayFactory();
        using var user = await SpeechEndpointTests.SignedInAsync(server, PlanTier.Light);
        await using var hold = new Hold(server);
        await hold.StartAsync(user, Chat, "screenshot");
        await hold.StartAsync(user, "/v1/ocr");
        await RefusedAsync(user, "/v1/image");
        await RefusedAsync(user, "/v1/image", "document");
        await hold.StartAsync(user, Chat);
        await hold.StartAsync(user, Chat, "document");
        await hold.CompleteAsync();
    }

    [Fact]
    public async Task Full_screenshot_pool_waits_without_blocking_other_work_or_forwarding_the_image()
    {
        using var server = new GatewayFactory();
        using var first = await SpeechEndpointTests.SignedInAsync(server, PlanTier.Light);
        using var second = await SpeechEndpointTests.SignedInAsync(server, PlanTier.Light);
        using var other = await SpeechEndpointTests.SignedInAsync(server, PlanTier.Light);
        await using var hold = new Hold(server);
        foreach (var client in new[] { first, second })
        {
            await hold.StartAsync(client, "/v1/image");
            await hold.StartAsync(client, "/v1/ocr");
        }

        var queued = SendAsync(other, "/v1/ocr");
        await hold.StartAsync(other, Chat);
        await hold.StartAsync(other, Chat, "document");
        Assert.False(queued.IsCompleted);
        Assert.Equal(6, server.Upstream.Calls.Count);
        await hold.CompleteAsync();
        using var response = await queued.WaitAsync(TimeSpan.FromSeconds(3));
        response.EnsureSuccessStatusCode();
        Assert.Equal(7, server.Upstream.Calls.Count);
    }

    [Fact]
    public async Task Timed_out_screenshot_keeps_the_operation_id_and_quota_available_for_one_retry()
    {
        using var server = new ShortWaitGatewayFactory();
        using var first = await SpeechEndpointTests.SignedInAsync(server, PlanTier.Light);
        using var other = await SpeechEndpointTests.SignedInAsync(server, PlanTier.Light);
        other.DefaultRequestHeaders.Add(GatewayEndpoints.RequestIdHeaderName, Guid.NewGuid().ToString("D"));
        await using var hold = new Hold(server);
        await hold.StartAsync(first, "/v1/image");
        await RefusedAsync(other, "/v1/ocr");
        Assert.Single(server.Upstream.Calls);
        Assert.Equal(0, (await other.GetFromJsonAsync<UsageDto>("/api/v1/account/usage"))?.UsedMonthlyChars);
        await hold.CompleteAsync();

        using var retry = await SendAsync(other, "/v1/ocr");
        retry.EnsureSuccessStatusCode();
        using var replay = await SendAsync(other, "/v1/ocr");
        Assert.Equal(HttpStatusCode.Conflict, replay.StatusCode);
        Assert.Equal(2, server.Upstream.Calls.Count);
        Assert.Equal(new GatewayOptions().ImageQuotaChars,
            (await other.GetFromJsonAsync<UsageDto>("/api/v1/account/usage"))?.UsedMonthlyChars);
    }

    [Fact]
    public async Task A_full_document_pool_rejects_another_account_without_taking_its_text_slot()
    {
        const string work = "document";
        const int total = 8, perAccount = 4;
        using var server = new GatewayFactory();
        using var first = await SpeechEndpointTests.SignedInAsync(server, PlanTier.Light);
        using var second = await SpeechEndpointTests.SignedInAsync(server, PlanTier.Light);
        using var other = await SpeechEndpointTests.SignedInAsync(server, PlanTier.Light);
        await using var hold = new Hold(server);
        for (var i = 0; i < total; i++)
            await hold.StartAsync(i < perAccount ? first : second, Chat, work);
        await RefusedAsync(other, Chat, work);
        await hold.StartAsync(other, Chat);

        await hold.CompleteAsync();
        await using var retry = new Hold(server);
        for (var i = 0; i < perAccount; i++) await retry.StartAsync(other, Chat, work);
        await retry.CompleteAsync();
    }

    [Theory]
    [InlineData("speech")]
    [InlineData("document, screenshot")]
    [InlineData("")]
    public async Task A_bad_chat_workload_cannot_reserve_quota_or_reach_the_provider(string workload)
    {
        using var server = new GatewayFactory();
        // TestServer 会把空头当作缺省，实际 HTTP 入口才保留它与旧版未传头的区别。
        server.UseKestrel(0);
        using var user = await SpeechEndpointTests.SignedInAsync(server, PlanTier.Light);
        using var response = await SendAsync(user, Chat, workload);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("workload_invalid", await response.Content.ReadAsStringAsync());
        Assert.Empty(server.Upstream.Calls);
    }

    [Fact]
    public async Task Changing_pool_does_not_turn_an_already_charged_operation_into_a_new_one()
    {
        using var server = new GatewayFactory();
        using var user = await SpeechEndpointTests.SignedInAsync(server, PlanTier.Light);
        user.DefaultRequestHeaders.Add(GatewayEndpoints.RequestIdHeaderName, Guid.NewGuid().ToString("D"));
        using var original = await SendAsync(user, Chat, "document");
        original.EnsureSuccessStatusCode();
        using var replay = await SendAsync(user, Chat, "screenshot");
        Assert.Equal(HttpStatusCode.Conflict, replay.StatusCode);
        Assert.Single(server.Upstream.Calls);
    }

    [Fact]
    public async Task A_member_can_use_all_http_workloads_after_the_paid_alert_threshold()
    {
        using var server = new TinyPaidBudgetGatewayFactory();
        using var member = await SpeechEndpointTests.SignedInAsync(server, PlanTier.Standard);
        foreach (var (path, workload) in new[] { (Chat, "text"), (Chat, "document"), (Chat, "screenshot"),
                     ("/v1/image", (string?)null), ("/v1/ocr", null) })
        {
            using var response = await SendAsync(member, path, workload);
            response.EnsureSuccessStatusCode();
        }
        Assert.Equal(5, server.Upstream.Calls.Count);
    }

    private static async Task RefusedAsync(HttpClient user, string path, string? work = null)
    {
        using var response = await SendAsync(user, path, work).WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
        Assert.Contains("rate_limited", await response.Content.ReadAsStringAsync());
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpClient user, string path, string? work = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path);
        if (work is not null) request.Headers.TryAddWithoutValidation(Header, work);
        request.Content = path switch
        {
            "/v1/image" => JsonContent.Create(new { input = new { image_url = Pixel, target_lang = "zh" } }),
            "/v1/ocr" => JsonContent.Create(new
            {
                model = "qwen-vl-ocr",
                input = new { messages = new[] { new { role = "user", content = new[] { new { image = Pixel } } } } }
            }),
            _ => JsonContent.Create(new
            {
                model = "qwen-mt-flash",
                messages = new[] { new { role = "user", content = "Collect the sample." } },
                translation_options = new { source_lang = "en", target_lang = "zh" }
            })
        };
        return await user.SendAsync(request);
    }

    private sealed class ShortWaitGatewayFactory : GatewayFactory
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Server:Gateway:MaxConcurrentScreenshotRequests"] = "1",
                ["Server:Gateway:ScreenshotQueueTimeoutSeconds"] = "1",
            }));
        }
    }

    private sealed class Hold : IAsyncDisposable
    {
        private readonly SemaphoreSlim _seen = new(0);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly List<Task<HttpResponseMessage>> _pending = [];

        public Hold(GatewayFactory server)
        {
            server.Upstream.BeforeReplyAsync = (request, ct) =>
            {
                Assert.False(request.Headers.Contains(Header));
                _seen.Release();
                return _release.Task.WaitAsync(ct);
            };
        }

        public async Task StartAsync(HttpClient user, string path, string? work = null)
        {
            var request = SendAsync(user, path, work);
            _pending.Add(request);
            var entered = _seen.WaitAsync(TimeSpan.FromSeconds(5));
            if (await Task.WhenAny(request, entered) == request)
                (await request).EnsureSuccessStatusCode();
            Assert.True(await entered);
        }

        public async Task CompleteAsync()
        {
            _release.TrySetResult();
            foreach (var response in await Task.WhenAll(_pending)) response.EnsureSuccessStatusCode();
        }

        public async ValueTask DisposeAsync()
        {
            _release.TrySetResult();
            foreach (var response in await Task.WhenAll(_pending)) response.Dispose();
            _seen.Dispose();
        }
    }
}
