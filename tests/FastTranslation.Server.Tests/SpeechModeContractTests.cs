using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text.Json;
using FastTranslation.Server.Api;
using FastTranslation.Server.Domain;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace FastTranslation.Server.Tests;

public sealed partial class LiveTranslationTests
{
    [Fact]
    public async Task Member_quote_uses_the_standard_base_and_the_member_live_rate()
    {
        using var factory = new LiveFactory();
        using var member = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Light);
        using var ready = await member.GetAsync("/v1/asr/standard");
        Assert.Equal(HttpStatusCode.BadRequest, ready.StatusCode);
        var usage = await member.GetFromJsonAsync<JsonElement>("/api/v1/account/usage");
        Assert.Equal(20, usage.GetProperty("standardSpeechCharsPerSecond").GetInt32());
        Assert.Equal(150, usage.GetProperty("liveSpeechCharsPerSecond").GetInt32());
    }

    [Fact]
    public async Task Checkout_and_resume_quote_the_purchased_terms_not_the_current_free_rate()
    {
        using var factory = new LiveFactory(withCheckout: true);
        using var client = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Free);
        factory.Services.GetRequiredService<GatewayOptions>().Speech.QuotaCharsPerSecond = 37;

        using var opened = await client.PostAsJsonAsync("/api/v1/orders", new CreateOrderRequest("light", "monthly", 2));
        opened.EnsureSuccessStatusCode();
        var order = await opened.Content.ReadFromJsonAsync<JsonElement>();
        client.DefaultRequestHeaders.Add("X-FT-Speech-Terms", "2");
        var current = await client.GetFromJsonAsync<JsonElement>("/api/v1/orders/current");
        foreach (var quote in new[] { order, current })
        {
            Assert.Equal(37, quote.GetProperty("standardSpeechCharsPerSecond").GetInt32());
            Assert.Equal(150, quote.GetProperty("liveSpeechCharsPerSecond").GetInt32());
        }
    }

    [Fact]
    public async Task Pending_orders_require_a_client_that_can_display_both_rates()
    {
        using var factory = new LiveFactory(withCheckout: true);
        using var client = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Free);
        var order = await OpenOrderAsync(client, "standard");
        Assert.Equal(150, order.LiveSpeechCharsPerSecond);

        using var current = await client.GetAsync("/api/v1/orders/current");
        using var lookup = await client.GetAsync($"/api/v1/orders/{order.Id}");
        using var submit = await client.PostAsJsonAsync($"/api/v1/orders/{order.Id}/submit",
            new SubmitOrderRequest("wechat", "400000000001"));
        foreach (var response in new[] { current, lookup, submit })
        {
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            Assert.Equal("speech_terms_update_required", (await response.Content.ReadFromJsonAsync<ErrorResponse>())!.Error);
        }

        client.DefaultRequestHeaders.Add("X-FT-Speech-Terms", "2");
        var resumed = await client.GetFromJsonAsync<OrderDto>("/api/v1/orders/current");
        Assert.Equal(150, resumed!.LiveSpeechCharsPerSecond);
        Assert.Equal("pending_payment", resumed.Status);
        Assert.NotEmpty(resumed.PaymentMethods);
    }

    [Fact]
    public async Task New_paid_purchase_shares_one_balance_between_standard_and_live()
    {
        using var factory = new LiveFactory(withCheckout: true);
        using var client = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Free);
        using var oldCheckout = await client.PostAsJsonAsync("/api/v1/orders", new CreateOrderRequest("standard", "monthly"));
        Assert.Equal("speech_terms_update_required", (await oldCheckout.Content.ReadFromJsonAsync<ErrorResponse>())!.Error);

        var order = await OpenOrderAsync(client, "standard");
        Assert.Equal(150, order.LiveSpeechCharsPerSecond);
        Assert.Equal(50, (await UsageAsync(client)).LiveSpeechCharsPerSecond);
        await ConfirmOrderAsync(client, order.Id, "paid");
        var before = await UsageAsync(client);
        Assert.Equal(1_880_000, before.RemainingMonthlyChars);
        Assert.Equal(50, before.StandardSpeechCharsPerSecond);
        Assert.Equal(150, before.LiveSpeechCharsPerSecond);

        using var obsoleteClient = await client.GetAsync(Path);
        Assert.Equal(HttpStatusCode.Conflict, obsoleteClient.StatusCode);
        client.DefaultRequestHeaders.Add("X-FT-Speech-Terms", "2");
        await CompleteStandardSessionAsync(factory, client);
        var afterStandard = await UsageAsync(client);
        Assert.Equal(500, afterStandard.UsedMonthlyChars);
        Assert.Equal(1_879_500, afterStandard.RemainingMonthlyChars);
        Assert.Null(afterStandard.UsedDailyChars);

        await CompleteBillableSessionAsync(factory, client, seconds: 10, expectedRate: 150);
        var afterLive = await UsageAsync(client);
        Assert.Equal(2000, afterLive.UsedMonthlyChars);
        Assert.Equal(1_878_000, afterLive.RemainingMonthlyChars);
        Assert.Equal(before.PeriodStart, afterLive.PeriodStart);
        Assert.Single(factory.Upstream.Calls);
    }

    [Theory]
    [InlineData("paid", true)]
    [InlineData("test", false)]
    [InlineData(null, false)]
    public async Task Renewal_and_activation_source_do_not_change_the_member_rate(string? receipt, bool renewing)
    {
        using var factory = new LiveFactory(withCheckout: true);
        using var client = await SpeechEndpointTests.SignedInAsync(factory, renewing ? PlanTier.Standard : PlanTier.Free);
        var order = await OpenOrderAsync(client, "standard");
        Assert.Equal(150, order.LiveSpeechCharsPerSecond);
        await ConfirmOrderAsync(client, order.Id, receipt);
        Assert.Equal(150, (await UsageAsync(client)).LiveSpeechCharsPerSecond);
        client.DefaultRequestHeaders.Add("X-FT-Speech-Terms", "2");
        await CompleteBillableSessionAsync(factory, client, seconds: 10, expectedRate: 150);
        Assert.Equal(1_500, (await UsageAsync(client)).UsedMonthlyChars);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Standard_only_acknowledges_confirmed_tail_and_can_reopen_immediately(bool confirmed)
    {
        using var factory = new LiveFactory(withCheckout: true);
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Standard);
        using var model = factory.StandardSocket;
        using var socket = await OpenStandardAsync(factory, http, model);
        await socket.SendBinaryAsync(new byte[32000]);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var buffer = new byte[32000];
        var audio = await model.ReceiveAsync(new ArraySegment<byte>(buffer), deadline.Token);
        Assert.Equal(WebSocketMessageType.Binary, audio.MessageType);
        await socket.SendTextAsync("""{"type":"stop"}""");
        await ReadStandardActionAsync(model, "finish-task");
        await model.SendTextAsync("""{"header":{"event":"result-generated"},"payload":{"output":{"sentence":{"sentence_id":1,"text":"The last words","sentence_end":false}},"usage":{"duration":6,"input_tokens":20,"output_tokens":0}}}""");
        await CaptionAsync(socket, 1, "The last words", "", false);
        if (confirmed)
        {
            await model.SendTextAsync("""{"header":{"event":"result-generated"},"payload":{"output":{"sentence":{"sentence_id":1,"text":"The last words.","sentence_end":true}}}}""");
            await model.SendTextAsync("""{"header":{"event":"task-finished"}}""");
            await CaptionAsync(socket, 1, "The last words.", "", false);
            await CaptionAsync(socket, 1, "The last words.", "translated", true);
        }

        Assert.Equal(6, (await ReceiveAsync(socket, "usage")).GetProperty("seconds").GetInt32());
        if (confirmed)
            await ReceiveAsync(socket, "finished");
        else
        {
            var close = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), deadline.Token);
            Assert.Equal(WebSocketMessageType.Close, close.MessageType);
        }

        // 不回第一条 WebSocket 的关闭握手，第二轮也必须能立刻开始。
        factory.PrepareNextStandardSession();
        using var nextModel = factory.StandardSocket;
        using var next = await OpenStandardAsync(factory, http, nextModel);
        await next.SendTextAsync("""{"type":"stop"}""");
        await ReadStandardActionAsync(nextModel, "finish-task");
        await nextModel.SendTextAsync("""{"header":{"event":"task-finished"}}""");
        await ReceiveAsync(next, "finished");
        Assert.Equal(300, (await UsageAsync(http)).UsedMonthlyChars);
    }

    [Theory]
    [InlineData("""{"type":"start","sampleRate":48000,"targetLanguage":"zh"}""")]
    [InlineData("""{"type":"start","sampleRate":16000,"targetLanguage":"invalid"}""")]
    [InlineData("""{"type":"start","sampleRate":16000}""")]
    public async Task Invalid_standard_setup_never_reserves_a_paid_minimum(string setup)
    {
        using var factory = new LiveFactory(withCheckout: true);
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Standard);
        using var socket = await ConnectAsync(factory, http, "/v1/asr/standard");
        await socket.SendTextAsync(setup);
        Assert.Equal("invalid_standard_setup", (await ReceiveAsync(socket, "error")).GetProperty("code").GetString());
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var close = await socket.ReceiveAsync(new ArraySegment<byte>(new byte[512]), deadline.Token);
        Assert.Equal(WebSocketMessageType.Close, close.MessageType);
        Assert.Equal(0, (await UsageAsync(http)).UsedMonthlyChars);
        Assert.Empty(factory.Upstream.Calls);
    }

    [Fact]
    public async Task Standard_reports_billable_progress_once_and_settles_without_double_charging()
    {
        using var factory = new LiveFactory(withCheckout: true);
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Light);
        using var model = factory.StandardSocket;
        using var socket = await OpenStandardAsync(factory, http, model);
        await socket.SendBinaryAsync(new byte[3200]);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await model.ReceiveAsync(new ArraySegment<byte>(new byte[3200]), deadline.Token);
        const string first = """{"header":{"event":"result-generated"},"payload":{"usage":{"duration":6,"input_tokens":28}}}""";
        await model.SendTextAsync(first);
        await model.SendTextAsync(first);
        Assert.Equal(6, (await ReceiveAsync(socket, "usage")).GetProperty("seconds").GetInt32());

        await socket.SendTextAsync("""{"type":"stop"}""");
        await ReadStandardActionAsync(model, "finish-task");
        await model.SendTextAsync("""{"header":{"event":"result-generated"},"payload":{"usage":{"duration":9,"input_tokens":36}}}""");
        await model.SendTextAsync("""{"header":{"event":"task-finished"}}""");
        Assert.Equal(9, (await ReceiveAsync(socket, "usage")).GetProperty("seconds").GetInt32());
        await ReceiveAsync(socket, "finished");
        Assert.Equal(450, (await UsageAsync(http)).UsedMonthlyChars);
    }

    [Fact]
    public async Task Standard_translation_failure_preserves_the_final_source_and_bills_only_the_voice_minimum()
    {
        using var factory = new LiveFactory(withCheckout: true);
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Light);
        factory.Upstream.Responder = (_, _) => StubUpstreamHandler.Json("{}", HttpStatusCode.BadRequest);
        using var model = factory.StandardSocket;
        using var socket = await OpenStandardAsync(factory, http, model);
        await socket.SendBinaryAsync(new byte[3200]);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await model.ReceiveAsync(new ArraySegment<byte>(new byte[3200]), deadline.Token);
        await socket.SendTextAsync("""{"type":"stop"}""");
        await ReadStandardActionAsync(model, "finish-task");
        await model.SendTextAsync("""{"header":{"event":"result-generated"},"payload":{"output":{"sentence":{"sentence_id":0,"text":"Snow.","sentence_end":true}}}}""");
        await model.SendTextAsync("""{"header":{"event":"task-finished"}}""");
        await CaptionAsync(socket, 0, "Snow.", "", false);
        await CaptionAsync(socket, 0, "Snow.", "", true);
        Assert.Equal(5, (await ReceiveAsync(socket, "usage")).GetProperty("seconds").GetInt32());
        await ReceiveAsync(socket, "finished");
        Assert.Single(factory.Upstream.Calls);
        Assert.Equal(250, (await UsageAsync(http)).UsedMonthlyChars);
    }

    [Fact]
    public async Task Standard_does_not_charge_twice_for_the_minimum_or_forward_audio_beyond_the_balance()
    {
        using var factory = new LiveFactory(withCheckout: true, maxSeconds: 60);
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Free);
        var before = await UsageAsync(http);
        var seconds = before.RemainingDailyChars!.Value / 50;
        using var model = factory.StandardSocket;
        using var socket = await OpenStandardAsync(factory, http, model);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var buffer = new ArraySegment<byte>(new byte[32000]);
        for (var i = 0; i < seconds; i++)
        {
            await socket.SendBinaryAsync(new byte[32000]);
            var frame = await model.ReceiveAsync(buffer, deadline.Token);
            Assert.Equal(WebSocketMessageType.Binary, frame.MessageType);
            Assert.Equal(32000, frame.Count);
        }
        await ReadStandardActionAsync(model, "finish-task");
        await model.SendTextAsync("""{"header":{"event":"task-finished"}}""");
        Assert.Equal(seconds, (await ReceiveAsync(socket, "usage")).GetProperty("seconds").GetInt32());
        Assert.Equal("session_limit", (await ReceiveAsync(socket, "error")).GetProperty("code").GetString());
        // 日额度按设备而非账号读取；只有指定设备的查询才能断言本次消费。
        var devices = await http.GetFromJsonAsync<DeviceListResponse>("/api/v1/account/devices");
        var device = Assert.Single(devices!.Devices);
        var after = (await http.GetFromJsonAsync<UsageDto>($"/api/v1/account/usage?deviceId={device.Id}"))!;
        Assert.Equal(0, after.RemainingDailyChars);
        Assert.Equal(before.RemainingMonthlyChars - seconds * 50, after.RemainingMonthlyChars);
    }

    [Fact]
    public async Task Standard_shortens_the_asr_silence_window_only_for_the_streaming_model()
    {
        using var factory = new LiveFactory();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Light);
        using var model = factory.StandardSocket;
        using var socket = await ConnectAsync(factory, http, "/v1/asr/standard");
        await socket.SendTextAsync("""{"type":"start","sampleRate":16000,"targetLanguage":"zh"}""");
        using var request = JsonDocument.Parse(await model.ReceiveTextAsync().WaitAsync(TimeSpan.FromSeconds(5)));
        var payload = request.RootElement.GetProperty("payload");
        Assert.Equal("qwen-audio-3.1-asr-flash-streaming", payload.GetProperty("model").GetString());
        Assert.Equal(200, payload.GetProperty("parameters").GetProperty("max_sentence_silence").GetInt32());
    }

    private static async Task<WebSocket> OpenStandardAsync(LiveFactory factory, HttpClient http, WebSocket model)
    {
        var socket = await ConnectAsync(factory, http, "/v1/asr/standard");
        await socket.SendTextAsync("""{"type":"start","sampleRate":16000,"targetLanguage":"zh"}""");
        await ReadStandardActionAsync(model, "run-task");
        await model.SendTextAsync("""{"header":{"event":"task-started"}}""");
        await ReceiveAsync(socket, "ready");
        return socket;
    }

    private static async Task ReadStandardActionAsync(WebSocket model, string action)
    {
        using var frame = JsonDocument.Parse(await model.ReceiveTextAsync().WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(action, frame.RootElement.GetProperty("header").GetProperty("action").GetString());
    }

    private static async Task<OrderDto> OpenOrderAsync(HttpClient http, string plan)
    {
        using var opened = await http.PostAsJsonAsync("/api/v1/orders", new CreateOrderRequest(plan, "monthly", 2));
        opened.EnsureSuccessStatusCode();
        return (await opened.Content.ReadFromJsonAsync<OrderDto>())!;
    }

    private static async Task ConfirmOrderAsync(HttpClient http, Guid id, string? receipt)
    {
        using var submit = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/orders/{id}/submit")
        {
            Content = JsonContent.Create(new SubmitOrderRequest("wechat", "42100101010101010202")),
        };
        submit.Headers.Add("X-FT-Speech-Terms", "2");
        using var submitted = await http.SendAsync(submit);
        submitted.EnsureSuccessStatusCode();
        using var confirm = new HttpRequestMessage(HttpMethod.Post,
            $"/api/v1/admin/orders/{id}/confirm" + (receipt is null ? "" : $"?receipt={receipt}"));
        confirm.Headers.Add(AdminEndpoints.HeaderName, ServerFactory.AdminToken);
        using var response = await http.SendAsync(confirm);
        response.EnsureSuccessStatusCode();
    }

    private static async Task<UsageDto> UsageAsync(HttpClient http) =>
        (await http.GetFromJsonAsync<UsageDto>("/api/v1/account/usage"))!;

    private static async Task CompleteStandardSessionAsync(LiveFactory factory, HttpClient http)
    {
        factory.Upstream.Responder = (_, _) => StubUpstreamHandler.Json(
            """{"choices":[{"message":{"content":"风停了。"}}],"usage":{"prompt_tokens":30,"completion_tokens":20}}""");
        var path = "/v1/asr/standard";
        using var socket = await ConnectAsync(factory, http, path);
        using var model = factory.StandardSocket;
        await socket.SendTextAsync("""{"type":"start","sampleRate":16000,"targetLanguage":"zh"}""");
        using var start = JsonDocument.Parse(await model.ReceiveTextAsync().WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal("run-task", start.RootElement.GetProperty("header").GetProperty("action").GetString());
        await model.SendTextAsync("""{"header":{"event":"task-started"}}""");
        var ready = await ReceiveAsync(socket, "ready");
        Assert.Equal("zh", ready.GetProperty("targetLanguage").GetString());
        Assert.Equal(50, ready.GetProperty("charsPerSecond").GetInt32());

        using var busy = await http.GetAsync(Path);
        Assert.Equal(HttpStatusCode.TooManyRequests, busy.StatusCode);
        await socket.SendBinaryAsync(new byte[32000]);
        using var audioDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var audio = await model.ReceiveAsync(new ArraySegment<byte>(new byte[32000]), audioDeadline.Token);
        Assert.Equal(WebSocketMessageType.Binary, audio.MessageType);
        await model.SendTextAsync("""{"header":{"event":"result-generated"},"payload":{"output":{"sentence":{"sentence_id":1,"text":"The wind","sentence_end":false}}}}""");
        await CaptionAsync(socket, 1, "The wind", "", false);
        Assert.Empty(factory.Upstream.Calls);

        await socket.SendTextAsync("""{"type":"stop"}""");
        using var stop = JsonDocument.Parse(await model.ReceiveTextAsync().WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal("finish-task", stop.RootElement.GetProperty("header").GetProperty("action").GetString());
        const string final = """{"header":{"event":"result-generated"},"payload":{"output":{"sentence":{"sentence_id":1,"text":"The wind stopped.","sentence_end":true}},"usage":{"duration":10,"input_tokens":30,"output_tokens":20}}}""";
        await model.SendTextAsync(final);
        await model.SendTextAsync(final);
        await model.SendTextAsync("""{"header":{"event":"task-finished"}}""");
        await CaptionAsync(socket, 1, "The wind stopped.", "", false);
        await CaptionAsync(socket, 1, "The wind stopped.", "风停了。", true);
        Assert.Equal(10, (await ReceiveAsync(socket, "usage")).GetProperty("seconds").GetInt32());
        await ReceiveAsync(socket, "finished");
        var call = Assert.Single(factory.Upstream.Calls);
        using var translated = JsonDocument.Parse(call.Body);
        Assert.Equal("qwen-mt-flash", translated.RootElement.GetProperty("model").GetString());
        Assert.Equal("Chinese", translated.RootElement.GetProperty("translation_options").GetProperty("target_lang").GetString());
    }
}
