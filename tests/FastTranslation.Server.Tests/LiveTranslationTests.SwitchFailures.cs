using System.Net.WebSockets;
using FastTranslation.Server.Domain;
using FastTranslation.Server.Gateway;
using FastTranslation.Server.Storage;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace FastTranslation.Server.Tests;

public sealed partial class LiveTranslationSwitchTests
{
    [Fact]
    public async Task Replacement_first_pair_is_not_mistaken_for_a_late_tailAsync()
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
        await next.SendTextAsync("""{"type":"conversation.item.input_audio_transcription.delta","item_id":"s","delta":"Wait."}""");
        var first = await ReceiveAsync(socket, "caption");
        Assert.True(first.GetProperty("afterGap").GetBoolean());
        await next.SendTextAsync("""{"type":"conversation.item.created","previous_item_id":"s","item":{"id":"t","role":"assistant"}}""");
        await next.SendTextAsync("""{"type":"response.text.delta","item_id":"t","delta":"等等。"}""");
        var pair = await ReceiveAsync(socket, "caption");
        Assert.Equal(first.Number("id"), pair.Number("id"));
        Assert.Equal("等等。", pair.String("target"));
        Assert.False(pair.GetProperty("afterGap").GetBoolean());
        await FinishLiveAsync(socket, next, 12);
    }

    [Theory]
    [InlineData("""{"type":"error","message":"upstream details"}""")]
    [InlineData("""{"type":"conversation.item.input_audio_transcription.failed"}""")]
    [InlineData("""{"type":"response.done","response":{"status":"failed"}}""")]
    [InlineData("{invalid-json")]
    [InlineData(FinishedStream)]
    public async Task Old_upstream_failure_during_switch_does_not_discard_accepted_audioAsync(string oldFailure)
    {
        var factory = await FreshFactoryAsync();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Free);
        using var socket = await OpenSwitchAsync(factory, http, 20);
        using var old = factory.UpstreamSocket;
        var pair = FakeWebSocket.CreatePair();
        using var next = pair.TestSide;
        factory.OnSwitch = async ct =>
        {
            await old.SendTextAsync(oldFailure);
            // 模拟上游仍在等待连接，让旧连接先行终止。
            await Task.Delay(150, ct);
            return pair.RelaySide;
        };
        await PrepareCutAsync(socket, old);
        var first = Tone(0, 5950)[..1280];
        var second = Tone(0, 5210)[..1280];
        await socket.SendBinaryAsync(first);
        await socket.SendBinaryAsync(second);
        await ReceiveAsync(next, "session.update");
        await next.SendTextAsync(Updated);
        await ReceiveAsync(socket, "speechResumed");
        Assert.Equal(first, (await ReceiveAsync(next, "input_audio_buffer.append")).GetProperty("audio").GetBytesFromBase64());
        Assert.Equal(second, (await ReceiveAsync(next, "input_audio_buffer.append")).GetProperty("audio").GetBytesFromBase64());
        await socket.SendTextAsync(StopStream);
        await ReceiveAsync(next, "session.finish");
        await next.SendTextAsync(FinishedStream);
        Assert.Equal(11, (await ReceiveAsync(socket, "usage")).Number("seconds"));
        Assert.Equal("live_failed", (await ReceiveAsync(socket, "error")).String("code"));
        Assert.Equal(220, await BilledCharsAsync(http));
    }

    [Fact]
    public async Task Pending_old_receipt_is_settled_before_fallback_when_the_new_link_failsAsync()
    {
        using var factory = new LiveFactory();
        var store = factory.Services.GetRequiredService<AccountStore>();
        var database = factory.Services.GetRequiredService<ServerDatabase>();
        var user = store.CreateUser("switch-billing@example.com", "hash", PlanTier.Free);
        var device = store.RegisterDevice(user.Id, "switch-test", "pc").Device!;
        Assert.True(store.TryReserveQuota(user.Id, device.Id, 600, PlanTier.Free, out var quota).Allowed);
        var usage = new LiveTranslationUsage(new SpeechOptions(), 30, store, database, user.Id,
            device.Id, quota, "speech_free", 20);
        var first = usage.BeginSegment();
        usage.Sent(first, 10160 * 32);
        first.HasCaption = true;
        var pair = FakeWebSocket.CreatePair();
        using var upstream = pair.TestSide;
        await using var link = new DashScopeLiveTranslationGateway.ModelLink(
            pair.RelaySide, new byte[4096], CancellationToken.None, 0, first);
        var pending = link.Read;
        await ReportAsync(upstream, 14, 4);
        await pending.WaitAsync(TimeSpan.FromSeconds(2));
        upstream.Abort();
        link.Finish();
        // 新连接送出 40 ms 后异常，不能把已有回执的 10.16 秒也算作丢失回执。
        usage.Sent(usage.BeginSegment(), 1280);
        Assert.Equal(2, await link.SettlePendingAsync(usage));
        Assert.Null(await link.SettlePendingAsync(usage));
        Assert.Equal(5, usage.Complete());
        Assert.Null(usage.Complete());
        store.ReleaseQuota(quota);
        Assert.Equal(100, store.ReadUsage(user.Id, device.Id).MonthlyChars);
    }

    [Fact]
    public async Task A_failed_finish_write_keeps_an_already_received_usage_frameAsync()
    {
        var pair = FakeWebSocket.CreatePair();
        using var upstream = pair.TestSide;
        var meter = new LiveTranslationUsage.Segment { SentBytes = 10 * 32000 };
        await using var link = new DashScopeLiveTranslationGateway.ModelLink(
            pair.RelaySide, new byte[4096], CancellationToken.None, 0, meter);
        var received = link.Read;
        await ReportAsync(upstream, 14, 4);
        await received.WaitAsync(TimeSpan.FromSeconds(2));
        // 回执已在网关读取缓冲里，关闭对端令 session.finish 写入失败。
        upstream.Abort();
        link.Finish();
        var frame = await link.TakeAsync();
        Assert.Equal(14, frame.GetProperty("response").GetProperty("usage")
            .GetProperty("input_tokens_details").GetProperty("audio_tokens").GetInt32());
        await Assert.ThrowsAsync<InvalidDataException>(() => link.ConfirmAsync());
        Assert.False(meter.IsConfirmed);
    }

    [Fact]
    public async Task Small_packet_limit_returns_each_pending_packet_to_the_old_link_onceAsync()
    {
        var factory = await FreshFactoryAsync();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Free);
        using var socket = await OpenSwitchAsync(factory, http, 20);
        using var old = factory.UpstreamSocket;
        using var next = AttachNext(factory);
        await PrepareCutAsync(socket, old);
        var packets = Enumerable.Range(0, 97).Select(i => Tone(0, 4500 + i * 11)[..320]).ToArray();
        await socket.SendBinaryAsync(packets[0]);
        await ReceiveAsync(next, "session.update");
        foreach (var packet in packets.Skip(1)) await socket.SendBinaryAsync(packet);
        var first = await ReceiveAsync(old, "input_audio_buffer.append").WaitAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(packets[0], first.GetProperty("audio").GetBytesFromBase64());
        foreach (var packet in packets.Skip(1))
            Assert.Equal(packet, (await ReceiveAsync(old, "input_audio_buffer.append")).GetProperty("audio").GetBytesFromBase64());
        await FinishLiveAsync(socket, old, 12);
    }

    [Fact]
    public async Task Premature_session_finished_uses_the_same_fallback_as_an_abnormal_disconnectAsync()
    {
        var factory = await FreshFactoryAsync();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Free);
        using var socket = await OpenSwitchAsync(factory, http, 20);
        using var upstream = factory.UpstreamSocket;
        var packet = Tone(0, 5900);
        for (var i = 0; i < 6; i++) await ForwardAsync(socket, upstream, packet);
        await upstream.SendTextAsync(FinishedStream);
        Assert.Equal(6, (await ReceiveAsync(socket, "usage")).Number("seconds"));
        Assert.Equal("live_failed", (await ReceiveAsync(socket, "error")).String("code"));
        Assert.Equal(120, await BilledCharsAsync(http));
    }

    [Fact]
    public async Task Recovery_during_a_stall_handshake_keeps_the_working_connectionAsync()
    {
        var factory = await FreshFactoryAsync();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Free);
        using var socket = await OpenSwitchAsync(factory, http, 20);
        using var old = factory.UpstreamSocket;
        using var next = AttachNext(factory);
        var voice = Tone(0, 6100);
        await ForwardAsync(socket, old, voice);
        await old.SendTextAsync("""{"type":"input_audio_buffer.speech_started","item_id":"s","audio_start_ms":0}""");
        await old.SendTextAsync("""{"type":"conversation.item.input_audio_transcription.delta","item_id":"s","delta":"A"}""");
        await CaptionAsync(socket, 1, "A", "", false);
        for (var i = 0; i < 7; i++) await ForwardAsync(socket, old, voice);
        await socket.SendBinaryAsync(voice);
        await ReceiveAsync(next, "session.update");
        await old.SendTextAsync("""{"type":"conversation.item.input_audio_transcription.delta","item_id":"s","delta":"gain"}""");
        await CaptionAsync(socket, 1, "Again", "", false);
        var frame = await ReceiveAsync(old, "input_audio_buffer.append").WaitAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(voice, frame.GetProperty("audio").GetBytesFromBase64());
        Assert.Equal(voice, await ForwardAsync(socket, old, voice));
        await FinishLiveAsync(socket, old, 10);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Audio_only_receipts_and_sustained_voice_recover_even_when_the_old_model_never_reports_speech(bool lostTail)
    {
        using var factory = new LiveFactory(maxSeconds: 45);
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Free);
        using var client = await OpenSwitchAsync(factory, http, 20);
        using var old = factory.UpstreamSocket;
        using var next = AttachNext(factory);
        var voice = Tone(0, 6000);
        for (var i = 0; i < 7; i++) await ForwardAsync(client, old, voice);
        await ReportAsync(old, 49, 0);
        Assert.Equal(7, (await ReceiveAsync(client, "usage")).Number("seconds"));

        await client.SendBinaryAsync(voice);
        await ReceiveAsync(next, "session.update").WaitAsync(TimeSpan.FromSeconds(2));
        await next.SendTextAsync(Updated);
        await ReceiveAsync(old, "session.finish");
        if (lostTail) await old.SendTextAsync("""{"type":"response.done","response":{"status":"failed"}}""");
        else await old.SendTextAsync(FinishedStream);
        var resumed = await ReceiveAsync(client, "speechResumed");
        Assert.Equal(voice, (await ReceiveAsync(next, "input_audio_buffer.append")).GetProperty("audio").GetBytesFromBase64());
        await next.SendTextAsync("""{"type":"conversation.item.input_audio_transcription.delta","item_id":"s","delta":"Next video"}""");
        var source = await ReceiveAsync(client, "caption");
        Assert.Equal(resumed.Number("id"), source.Number("id"));
        Assert.Equal("Next video", source.String("text"));
        await next.SendTextAsync("""{"type":"conversation.item.created","previous_item_id":"s","item":{"id":"t","role":"assistant"}}""");
        await next.SendTextAsync("""{"type":"response.text.delta","item_id":"t","delta":"下一条视频"}""");
        await CaptionAsync(client, source.Number("id")!.Value, "Next video", "下一条视频", false);
        if (lostTail)
        {
            await client.SendTextAsync(StopStream);
            await ReceiveAsync(next, "session.finish");
            await next.SendTextAsync(FinishedStream);
            Assert.Equal(8, (await ReceiveAsync(client, "usage")).Number("seconds"));
            Assert.Equal("live_failed", (await ReceiveAsync(client, "error")).String("code"));
        }
        else await FinishLiveAsync(client, next, 8);
        Assert.Equal(2, factory.Connections);
        Assert.Equal(160, await BilledCharsAsync(http));
    }

    [Fact]
    public async Task Actual_source_text_without_a_speech_event_keeps_the_current_connection()
    {
        var factory = await FreshFactoryAsync();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Free);
        using var client = await OpenSwitchAsync(factory, http, 20);
        using var old = factory.UpstreamSocket;
        using var next = AttachNext(factory);
        var voice = Tone(0, 6000);
        for (var i = 0; i < 6; i++) await ForwardAsync(client, old, voice);
        await old.SendTextAsync("""{"type":"conversation.item.input_audio_transcription.delta","item_id":"s","delta":"Fresh words"}""");
        await CaptionAsync(client, 1, "Fresh words", "", false);
        for (var i = 7; i <= 10; i++)
        {
            await ForwardAsync(client, old, voice);
            await ReportAsync(old, 7 * i, 0);
            Assert.Equal(i, (await ReceiveAsync(client, "usage")).Number("seconds"));
        }
        await FinishLiveAsync(client, old, 0);
        Assert.Equal(1, factory.Connections);
    }

    [Fact]
    public async Task A_completely_unresponsive_model_is_replaced_once_while_sustained_voice_is_sent()
    {
        using var factory = new LiveFactory(maxSeconds: 45);
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Free);
        using var client = await OpenSwitchAsync(factory, http, 20);
        using var old = factory.UpstreamSocket;
        using var next = AttachNext(factory);
        var voice = Tone(0, 6000);
        for (var i = 0; i < 11; i++) await ForwardAsync(client, old, voice);
        await client.SendBinaryAsync(voice);
        await ReceiveAsync(next, "session.update").WaitAsync(TimeSpan.FromSeconds(2));
        await next.SendTextAsync(Updated);
        await ReceiveAsync(old, "session.finish");
        await old.SendTextAsync(FinishedStream);
        var resumed = await ReceiveAsync(client, "speechResumed");
        Assert.Equal(voice, (await ReceiveAsync(next, "input_audio_buffer.append")).GetProperty("audio").GetBytesFromBase64());
        for (var i = 0; i < 13; i++) Assert.Equal(voice, await ForwardAsync(client, next, voice));
        await next.SendTextAsync("""{"type":"conversation.item.input_audio_transcription.delta","item_id":"s","delta":"Recovered"}""");
        await CaptionAsync(client, resumed.Number("id")!.Value, "Recovered", "", false);
        await FinishLiveAsync(client, next, 14);
        Assert.Equal(2, factory.Connections);
        Assert.Equal(280, await BilledCharsAsync(http));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Audio_only_receipts_do_not_turn_silence_or_sustained_bass_into_a_recovery(bool music)
    {
        var factory = await FreshFactoryAsync();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Free);
        using var client = await OpenSwitchAsync(factory, http, 20);
        using var old = factory.UpstreamSocket;
        using var next = AttachNext(factory);
        var pcm = music ? Tone(12000, 1000) : new byte[32000];
        for (var i = 1; i <= 10; i++)
        {
            await ForwardAsync(client, old, pcm);
            await ReportAsync(old, 7 * i, 0);
            Assert.Equal(i, (await ReceiveAsync(client, "usage")).Number("seconds"));
        }
        await FinishLiveAsync(client, old, 0);
        Assert.Equal(1, factory.Connections);
    }

    [Fact]
    public async Task Switching_after_bass_and_silence_keeps_the_onset_filter_and_old_client_contractAsync()
    {
        var factory = await FreshFactoryAsync();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Free);
        using var socket = await ConnectAsync(factory, http);
        using var old = factory.UpstreamSocket;
        using var next = AttachNext(factory);
        await socket.SendTextAsync("""{"type":"start","sampleRate":16000,"targetLanguage":"en"}""");
        await ReceiveAsync(old, "session.update");
        var english = Updated.Replace("\"zh\"", "\"en\"", StringComparison.Ordinal);
        await old.SendTextAsync(english);
        await ReceiveAsync(socket, "ready");
        var clear = Tone(0, 6000);
        for (var i = 0; i < 9; i++) await ForwardAsync(socket, old, clear);
        await old.SendTextAsync("""{"type":"input_audio_buffer.speech_started","item_id":"s","audio_start_ms":8800}""");
        await old.SendTextAsync("""{"type":"conversation.item.input_audio_transcription.delta","item_id":"s","delta":"前段"}""");
        await CaptionAsync(socket, 1, "前段", "", false);
        await ForwardAsync(socket, old, Tone(12000, 4000));
        await ForwardAsync(socket, old, new byte[12800]);
        var mixed = Tone(4500, 6000);
        await socket.SendBinaryAsync(mixed);
        var config = (await ReceiveAsync(next, "session.update")).GetProperty("session");
        Assert.Equal("en", config.GetProperty("translation").String("language"));
        AssertLiveDetection(config);
        await next.SendTextAsync(english);
        await ReceiveAsync(old, "session.finish");
        await old.SendTextAsync(FinishedStream);
        var sent = (await ReceiveAsync(next, "input_audio_buffer.append")).GetProperty("audio").GetBytesFromBase64();
        Assert.True(Amplitude(sent, 80) < 1600);
        Assert.InRange(Amplitude(sent, 1200), 10800, 13200);
        await ForwardAsync(socket, next, mixed);
        await ForwardAsync(socket, next, mixed);
        Assert.Equal(mixed, await ForwardAsync(socket, next, mixed));
        // 没有订阅 speechResumed 的旧桌面只会收到字幕、用量和结束事件。
        await FinishLiveAsync(socket, next, 11);
    }
}
