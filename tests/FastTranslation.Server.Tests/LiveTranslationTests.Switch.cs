using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text.Json;
using FastTranslation.Server.Domain;
using FastTranslation.Server.Gateway;
using FastTranslation.Server.Storage;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace FastTranslation.Server.Tests;

public sealed partial class LiveTranslationSwitchTests
{
    private const string SwitchStart = """{"type":"start","sampleRate":16000,"notifyResume":true}""";
    private const string StopStream = """{"type":"stop"}""";
    private const string FinishedStream = """{"type":"session.finished"}""";

    [Fact]
    public async Task Continued_originals_cannot_mask_a_stalled_translation_after_a_working_pairAsync()
    {
        var factory = await FreshFactoryAsync();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Free);
        using var client = await OpenSwitchAsync(factory, http, 20);
        using var old = factory.UpstreamSocket;
        using var next = AttachNext(factory);
        await BeginNextAsync(old, 0);
        await old.SendTextAsync("""{"type":"response.text.delta","item_id":"reply","delta":"开始"}""");
        await ReceiveAsync(client, "caption");
        var audio = Tone(0, 6000);
        for (var i = 0; i < 12; i++)
        {
            await old.SendTextAsync("""{"type":"conversation.item.input_audio_transcription.delta","item_id":"next","delta":" more"}""");
            await ReceiveAsync(client, "caption");
            await ForwardAsync(client, old, i == 11 ? audio[..^1280] : audio);
        }
        await SwitchAndForwardAsync(client, old, next);
        var notice = await ReceiveAsync(client, "speechResumed");
        await old.SendTextAsync(FinishedStream);
        await next.SendTextAsync("""{"type":"conversation.item.input_audio_transcription.delta","item_id":"n","delta":"Recovered"}""");
        await CaptionAsync(client, notice.Number("id")!.Value, "Recovered", "", false);
        await FinishLiveAsync(client, next, 13);
    }

    [Theory]
    [InlineData(false, false, true)]
    [InlineData(true, false, false)]
    [InlineData(true, true, true)]
    public void Translation_monitor_requires_prior_translation_active_speech_and_no_music(
        bool translated, bool music, bool speaking)
    {
        var policy = new LiveSwitchPolicy();
        var clock = new LiveAudioBreak();
        var audio = Tone(0, 6000);
        if (translated) policy.Progress(clock);
        for (var i = 0; i < 16; i++)
        {
            policy.Progress(clock, translated: false);
            clock.Observe(audio);
            Assert.False(policy.ShouldSwitch(clock, speaking, music));
        }
    }

    [Fact]
    public void Only_target_progress_cancels_a_translation_only_recovery_and_rearms_it()
    {
        var policy = new LiveSwitchPolicy();
        var clock = new LiveAudioBreak();
        var audio = Tone(0, 6000);
        policy.Progress(clock);
        for (var i = 0; i < 12; i++)
        {
            policy.Progress(clock, translated: false);
            clock.Observe(audio);
        }
        Assert.True(policy.ShouldSwitch(clock, true));
        policy.Progress(clock, translated: false);
        Assert.True(policy.HasRetriedStall);
        policy.Progress(clock);
        Assert.False(policy.HasRetriedStall);
        Assert.False(policy.ShouldSwitch(clock, true));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task First_visible_draft_after_an_empty_replacement_turn_starts_the_new_pictureAsync(bool targetFirst)
    {
        var factory = await FreshFactoryAsync();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Free);
        using var client = await OpenSwitchAsync(factory, http, 20);
        using var old = factory.UpstreamSocket;
        using var next = AttachNext(factory);
        await PrepareCutAsync(client, old);
        await SwitchAndForwardAsync(client, old, next);
        var notice = await ReceiveAsync(client, "speechResumed");
        await old.SendTextAsync(FinishedStream);
        await EmptyTurnAsync(next, 400);
        await BeginNextAsync(next, 430);
        const string source = """{"type":"conversation.item.input_audio_transcription.delta","item_id":"next","delta":"New"}""";
        const string target = """{"type":"response.text.delta","item_id":"reply","delta":"新"}""";
        await next.SendTextAsync(targetFirst ? target : source);
        var first = await ReceiveAsync(client, "caption");
        Assert.Equal(notice.Number("id") + 1, first.Number("id"));
        Assert.True(first.GetProperty("afterGap").GetBoolean());
        Assert.True(notice.GetProperty("startsNewStream").GetBoolean());
        await next.SendTextAsync(targetFirst ? source : target);
        Assert.False((await ReceiveAsync(client, "caption")).GetProperty("afterGap").GetBoolean());
        await next.SendTextAsync("""{"type":"conversation.item.input_audio_transcription.delta","item_id":"another","delta":"Later"}""");
        Assert.False((await ReceiveAsync(client, "caption")).GetProperty("afterGap").GetBoolean());
        await FinishLiveAsync(client, next, 12);
    }

    [Fact]
    public async Task Video_switch_keeps_one_member_session_and_separates_interleaved_cumulative_receiptsAsync()
    {
        using var factory = new LiveFactory();
        using var member = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Light);
        member.DefaultRequestHeaders.Add("X-FT-Speech-Terms", "2");
        using var socket = await OpenSwitchAsync(factory, member, 150);
        using var old = factory.UpstreamSocket;
        using var next = AttachNext(factory);
        await PrepareCutAsync(socket, old);
        await ReportAsync(old, 29, 4);
        Assert.Equal(5, (await ReceiveAsync(socket, "usage")).Number("seconds"));
        await SwitchAndForwardAsync(socket, old, next);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await member.GetAsync(Path)).StatusCode);
        var resumed = (await ReceiveAsync(socket, "speechResumed")).Number("id");
        await next.SendTextAsync("""{"type":"conversation.item.input_audio_transcription.delta","item_id":"s","delta":"New"}""");
        var first = await ReceiveAsync(socket, "caption");
        Assert.True(first.Number("id") > 1);
        Assert.Equal(resumed, first.Number("id"));
        Assert.Equal("New", first.String("text"));
        Assert.True(first.GetProperty("afterGap").GetBoolean());
        // 两边的 id 相同，旧终稿仍归到旧句。第二段只有一个音频 Token，不另外算最低五秒。
        await ReportAsync(next, 1, 2);
        await ReportAsync(next, 1, 2);
        await ReportAsync(old, 36, 7);
        Assert.Equal(6, (await ReceiveAsync(socket, "usage")).Number("seconds"));
        await ReportAsync(old, 29, 4);
        await ReportAsync(old, 36, 7);
        await old.SendTextAsync("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"s","transcript":"Old."}""");
        await CaptionAsync(socket, 1, "Old.", "", false);
        await old.SendTextAsync(FinishedStream);
        await FinishLiveAsync(socket, next, 0);
        Assert.Equal(2, factory.Connections);
        Assert.Equal(900, await BilledCharsAsync(member));
        var store = factory.Services.GetRequiredService<AccountStore>();
        Assert.Equal(37 * 2 + 9 * 3, store.ReadTodayCostMicros("speech_paid"));
        Assert.Equal(HttpStatusCode.BadRequest, (await member.GetAsync(Path)).StatusCode);
    }

    [Fact]
    public async Task Video_switch_merges_unreported_pcm_with_observed_audio_before_rounding_onceAsync()
    {
        var factory = await FreshFactoryAsync();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Free);
        using var socket = await OpenSwitchAsync(factory, http, 20);
        using var old = factory.UpstreamSocket;
        using var next = AttachNext(factory);
        await PrepareCutAsync(socket, old);
        await SwitchAndForwardAsync(socket, old, next);
        await ReceiveAsync(socket, "speechResumed");
        await old.SendTextAsync(FinishedStream);
        await ReportAsync(next, 2, 1);
        Assert.Equal(1, (await ReceiveAsync(socket, "usage")).Number("seconds"));
        // 10.16 秒无回执旧音频加 2/7 秒新音频，只在整场收尾取一次整。
        await FinishLiveAsync(socket, next, 11);
        Assert.Equal(220, await BilledCharsAsync(http));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Video_switch_handshake_failure_sends_pending_audio_only_to_the_original_sessionAsync(bool reject)
    {
        var factory = await FreshFactoryAsync();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Free);
        using var socket = await OpenSwitchAsync(factory, http, 20);
        using var old = factory.UpstreamSocket;
        using var next = AttachNext(factory);
        await PrepareCutAsync(socket, old);
        var first = Tone(0, 4500)[..1280];
        var second = Tone(0, 5600)[..1280];
        await socket.SendBinaryAsync(first);
        await ReceiveAsync(next, "session.update");
        await socket.SendBinaryAsync(second);
        if (reject) await next.SendTextAsync(Updated.Replace("\"zh\"", "\"es\"", StringComparison.Ordinal));
        Assert.Equal(first, (await ReceiveAsync(old, "input_audio_buffer.append")).GetProperty("audio").GetBytesFromBase64());
        Assert.Equal(second, (await ReceiveAsync(old, "input_audio_buffer.append")).GetProperty("audio").GetBytesFromBase64());
        Assert.Equal(2, factory.Connections);
        await FinishLiveAsync(socket, old, 11);
        Assert.Equal(220, await BilledCharsAsync(http));
    }

    [Fact]
    public async Task Video_switch_ignores_soft_pauses_and_fresh_text_but_recovers_once_for_sustained_speechAsync()
    {
        using var factory = new LiveFactory(maxSeconds: 45);
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Free);
        using var socket = await OpenSwitchAsync(factory, http, 20);
        using var old = factory.UpstreamSocket;
        using var next = AttachNext(factory);
        var voice = Tone(0, 6000);
        for (var i = 0; i < 10; i++) await ForwardAsync(socket, old, voice);
        await old.SendTextAsync("""{"type":"input_audio_buffer.speech_started","item_id":"s","audio_start_ms":9800}""");
        for (var i = 0; i < 2; i++)
        {
            await old.SendTextAsync("""{"type":"conversation.item.input_audio_transcription.delta","item_id":"s","delta":"A"}""");
            await ReceiveAsync(socket, "caption");
            await ForwardAsync(socket, old, new byte[32 * 50]);
            for (var j = 0; j < 4; j++) await ForwardAsync(socket, old, voice);
        }
        Assert.Equal(1, factory.Connections);
        // 已开口，持续送入有声 PCM，八秒没有文字进展。
        for (var i = 0; i < 3; i++) await ForwardAsync(socket, old, voice);
        await socket.SendBinaryAsync(voice);
        await ReceiveAsync(next, "session.update");
        await next.SendTextAsync(Updated);
        await ReceiveAsync(old, "session.finish");
        await old.SendTextAsync(FinishedStream);
        await ReceiveAsync(socket, "speechResumed");
        await ReceiveAsync(next, "input_audio_buffer.append");
        await next.SendTextAsync("""{"type":"input_audio_buffer.speech_started","item_id":"s","audio_start_ms":0}""");
        for (var i = 0; i < 12; i++) await ForwardAsync(socket, next, voice);
        // 旧段已发 10 + 2 × (0.05 + 4) + 3 秒，最后一包交给新段。新段正常结束且无字、无回执。
        await FinishLiveAsync(socket, next, 22);
        Assert.Equal(2, factory.Connections);
    }

    [Fact]
    public void Video_switch_does_not_charge_background_music_to_the_next_speech_stall_timer()
    {
        var policy = new LiveSwitchPolicy();
        var audio = new LiveAudioBreak();
        var background = Tone(0, 6000);
        policy.SpeechStarted(audio);
        policy.Progress(audio);
        for (var i = 0; i < 9; i++)
        {
            audio.Observe(background);
            Assert.False(policy.ShouldSwitch(audio, false));
        }
        policy.SpeechStarted(audio);
        for (var i = 0; i < 8; i++)
        {
            audio.Observe(background);
            Assert.Equal(i == 7, policy.ShouldSwitch(audio, true));
        }
    }

    [Fact]
    public void Video_switch_never_moves_the_end_of_a_previous_clip_in_a_large_packet()
    {
        var audio = new LiveAudioBreak();
        var voice = Tone(0, 6000)[..1280];
        audio.Observe(voice);
        audio.Observe([.. voice, .. new byte[32 * 160], .. voice]);
        Assert.False(audio.HasCut);
        Assert.True(audio.Matches(80, 240));
    }

    [Fact]
    public async Task Video_switch_keeps_old_captions_flowing_during_setup_and_drains_queued_audio_in_orderAsync()
    {
        var factory = await FreshFactoryAsync();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Free);
        using var socket = await OpenSwitchAsync(factory, http, 20);
        using var old = factory.UpstreamSocket;
        using var next = AttachNext(factory);
        await PrepareCutAsync(socket, old);
        var audio = Enumerable.Range(0, 48).Select(i => Tone(0, 4400 + i)[..1280]).ToArray();
        await socket.SendBinaryAsync(audio[0]);
        await ReceiveAsync(next, "session.update");
        foreach (var packet in audio.Skip(1)) await socket.SendBinaryAsync(packet);
        await old.SendTextAsync("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"s","transcript":"Old."}""");
        await CaptionAsync(socket, 1, "Old.", "", false);
        await next.SendTextAsync(Updated);
        await ReceiveAsync(old, "session.finish");
        await old.SendTextAsync(FinishedStream);
        await ReceiveAsync(socket, "speechResumed");
        foreach (var packet in audio)
            Assert.Equal(packet, (await ReceiveAsync(next, "input_audio_buffer.append")).GetProperty("audio").GetBytesFromBase64());
        await FinishLiveAsync(socket, next, 11);
    }

    [Fact]
    public async Task Video_switch_stop_cancels_pending_setup_and_finishes_all_accepted_audio_on_old_socketAsync()
    {
        var factory = await FreshFactoryAsync();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Free);
        using var socket = await OpenSwitchAsync(factory, http, 20);
        using var old = factory.UpstreamSocket;
        using var next = AttachNext(factory);
        await PrepareCutAsync(socket, old);
        var first = Tone(0, 4000)[..1280];
        var second = Tone(0, 4300)[..1280];
        await socket.SendBinaryAsync(first);
        await ReceiveAsync(next, "session.update");
        await socket.SendBinaryAsync(second);
        await socket.SendTextAsync(StopStream);
        var frame = await ReceiveAsync(old, "input_audio_buffer.append").WaitAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(first, frame.GetProperty("audio").GetBytesFromBase64());
        Assert.Equal(second, (await ReceiveAsync(old, "input_audio_buffer.append")).GetProperty("audio").GetBytesFromBase64());
        await ReceiveAsync(old, "session.finish");
        await old.SendTextAsync(FinishedStream);
        Assert.Equal(11, (await ReceiveAsync(socket, "usage")).Number("seconds"));
        await ReceiveAsync(socket, "finished");
        Assert.Equal(220, await BilledCharsAsync(http));
    }

    [Fact]
    public async Task Video_switch_preserves_queued_audio_when_old_socket_disconnects_during_setupAsync()
    {
        var factory = await FreshFactoryAsync();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Free);
        using var socket = await OpenSwitchAsync(factory, http, 20);
        using var old = factory.UpstreamSocket;
        var pair = FakeWebSocket.CreatePair();
        using var next = pair.TestSide;
        factory.OnSwitch = async ct =>
        {
            old.Abort();
            // 模拟仍在握手的网络，确保旧连接的读取先报错。
            await Task.Delay(150, ct);
            return pair.RelaySide;
        };
        await PrepareCutAsync(socket, old);
        var packet = Tone(0, 4250)[..1280];
        await socket.SendBinaryAsync(packet);
        await ReceiveAsync(next, "session.update");
        await socket.SendBinaryAsync(packet);
        await next.SendTextAsync(Updated);
        await ReceiveAsync(socket, "speechResumed");
        for (var i = 0; i < 2; i++)
            Assert.Equal(packet, (await ReceiveAsync(next, "input_audio_buffer.append")).GetProperty("audio").GetBytesFromBase64());
        await socket.SendTextAsync(StopStream);
        await ReceiveAsync(next, "session.finish");
        await next.SendTextAsync(FinishedStream);
        Assert.Equal(11, (await ReceiveAsync(socket, "usage")).Number("seconds"));
        Assert.Equal("live_failed", (await ReceiveAsync(socket, "error")).String("code"));
        Assert.Equal(220, await BilledCharsAsync(http));
    }

    [Fact]
    public async Task Video_switch_limits_pending_packets_and_does_not_skip_the_overflow_packetAsync()
    {
        var factory = await FreshFactoryAsync();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Free);
        using var socket = await OpenSwitchAsync(factory, http, 20);
        using var old = factory.UpstreamSocket;
        using var next = AttachNext(factory);
        await PrepareCutAsync(socket, old);
        var first = Tone(0, 4300)[..1280];
        await socket.SendBinaryAsync(first);
        await ReceiveAsync(next, "session.update");
        var large = Tone(0, 5500);
        for (var i = 0; i < 3; i++) await socket.SendBinaryAsync(large);
        Assert.Equal(first, (await ReceiveAsync(old, "input_audio_buffer.append")).GetProperty("audio").GetBytesFromBase64());
        for (var i = 0; i < 3; i++)
            Assert.Equal(large, (await ReceiveAsync(old, "input_audio_buffer.append")).GetProperty("audio").GetBytesFromBase64());
        await FinishLiveAsync(socket, old, 14);
        Assert.Equal(280, await BilledCharsAsync(http));
    }

    [Fact]
    public async Task Video_switch_respects_one_minimum_and_one_session_limit_across_segmentsAsync()
    {
        using var factory = new LiveFactory(maxSeconds: 12);
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Free);
        using var socket = await OpenSwitchAsync(factory, http, 20);
        using var old = factory.UpstreamSocket;
        using var next = AttachNext(factory);
        await PrepareCutAsync(socket, old);
        await ReportAsync(old, 1, 1);
        Assert.Equal(1, (await ReceiveAsync(socket, "usage")).Number("seconds"));
        await SwitchAndForwardAsync(socket, old, next);
        await ReceiveAsync(socket, "speechResumed");
        await old.SendTextAsync(FinishedStream);
        await ReportAsync(next, 2, 1);
        var overflow = Tone(0, 5500);
        await socket.SendBinaryAsync(overflow);
        var last = await ReceiveAsync(next, "input_audio_buffer.append");
        Assert.Equal(overflow[..(32 * 800)], last.GetProperty("audio").GetBytesFromBase64());
        await ReceiveAsync(next, "session.finish");
        await next.SendTextAsync(FinishedStream);
        Assert.Equal(5, (await ReceiveAsync(socket, "usage")).Number("seconds"));
        Assert.Equal("session_limit", (await ReceiveAsync(socket, "error")).String("code"));
        Assert.Equal(100, await BilledCharsAsync(http));
    }

    [Fact]
    public async Task Video_switch_lost_tail_allows_new_audio_but_does_not_report_a_clean_finishAsync()
    {
        var factory = await FreshFactoryAsync();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Free);
        using var socket = await OpenSwitchAsync(factory, http, 20);
        using var old = factory.UpstreamSocket;
        using var next = AttachNext(factory);
        await PrepareCutAsync(socket, old);
        await SwitchAndForwardAsync(socket, old, next);
        await ReceiveAsync(socket, "speechResumed");
        old.Abort();
        var packet = Tone(0, 4100);
        Assert.Equal(packet, await ForwardAsync(socket, next, packet));
        await ReportAsync(next, 7, 3);
        Assert.Equal(1, (await ReceiveAsync(socket, "usage")).Number("seconds"));
        await socket.SendTextAsync(StopStream);
        await ReceiveAsync(next, "session.finish");
        await next.SendTextAsync(FinishedStream);
        Assert.Equal(12, (await ReceiveAsync(socket, "usage")).Number("seconds"));
        Assert.Equal("live_failed", (await ReceiveAsync(socket, "error")).String("code"));
        Assert.Equal(240, await BilledCharsAsync(http));
        Assert.Equal(HttpStatusCode.BadRequest, (await http.GetAsync(Path)).StatusCode);
    }

    private static async Task<WebSocket> OpenSwitchAsync(LiveFactory factory, HttpClient http, int rate)
    {
        var socket = await ConnectAsync(factory, http);
        await socket.SendTextAsync(SwitchStart);
        await ReceiveAsync(factory.UpstreamSocket, "session.update");
        await factory.UpstreamSocket.SendTextAsync(Updated);
        Assert.Equal(rate, (await ReceiveAsync(socket, "ready")).Number("charsPerSecond"));
        return socket;
    }

    private static WebSocket AttachNext(LiveFactory factory)
    {
        var pair = FakeWebSocket.CreatePair();
        factory.OnSwitch = _ => Task.FromResult<WebSocket>(pair.RelaySide);
        return pair.TestSide;
    }

    private static async Task PrepareCutAsync(WebSocket client, WebSocket model, int silenceMs = 160)
    {
        var voice = Tone(0, 6000);
        for (var i = 0; i < 9; i++) await ForwardAsync(client, model, voice);
        await model.SendTextAsync("""{"type":"input_audio_buffer.speech_started","item_id":"s","audio_start_ms":8800}""");
        await model.SendTextAsync("""{"type":"conversation.item.input_audio_transcription.delta","item_id":"s","delta":"Old"}""");
        await CaptionAsync(client, 1, "Old", "", false);
        await ForwardAsync(client, model, voice);
        await ForwardAsync(client, model, new byte[32 * silenceMs]);
    }

    private static async Task SwitchAndForwardAsync(WebSocket client, WebSocket old, WebSocket next)
    {
        var first = Tone(0, 6200)[..1280];
        await client.SendBinaryAsync(first);
        var request = (await ReceiveAsync(next, "session.update")).GetProperty("session");
        Assert.Equal("zh", request.GetProperty("translation").String("language"));
        Assert.Equal("text", Assert.Single(request.GetProperty("output_modalities").EnumerateArray()).GetString());
        await next.SendTextAsync(Updated);
        await ReceiveAsync(old, "session.finish");
        Assert.Equal(first, (await ReceiveAsync(next, "input_audio_buffer.append")).GetProperty("audio").GetBytesFromBase64());
        var rest = Tone(0, 6400);
        Assert.Equal(rest, await ForwardAsync(client, next, rest));
    }

    private static Task ReportAsync(WebSocket model, int audio, int text) =>
        model.SendTextAsync(JsonSerializer.Serialize(new
        {
            type = "response.done",
            response = new { usage = new { input_tokens_details = new { audio_tokens = audio }, output_tokens = text } }
        }));

    private static async Task<int> BilledCharsAsync(HttpClient http) =>
        (await http.GetFromJsonAsync<JsonElement>("/api/v1/account/usage")).GetProperty("usedMonthlyChars").GetInt32();
}
