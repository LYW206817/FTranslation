using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text.Json;
using FastTranslation.Server.Api;
using FastTranslation.Server.Domain;
using FastTranslation.Server.Gateway;
using FastTranslation.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace FastTranslation.Server.Tests;

public sealed partial class LiveTranslationTests
{
    private const string Path = "/v1/asr/live";
    private const string Start = """{"type":"start","sampleRate":16000}""";
    private const string Updated = """{"type":"session.updated","session":{"output_modalities":["text"],"translation":{"language":"zh"}}}""";

    [Theory]
    [InlineData("", "2")]
    [InlineData("foo.example.com", "2")]
    [InlineData("space@host", "2")]
    [InlineData("workspace", "0")]
    public async Task Incomplete_live_configuration_does_not_open_an_upstream(string workspace, string rate)
    {
        using var factory = new LiveFactory(workspace, rate);
        using var client = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Free);
        using var result = await client.GetAsync(Path);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, result.StatusCode);
        Assert.Null(factory.Endpoint);
    }

    [Fact]
    public async Task Only_approved_text_configuration_can_receive_audio_and_end_with_the_last_sentence()
    {
        using var factory = new LiveFactory();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Free);
        using var probe = await http.GetAsync(Path);
        Assert.Equal(HttpStatusCode.BadRequest, probe.StatusCode);
        Assert.Null(factory.Endpoint);
        using var socket = await ConnectAsync(factory, http);
        using var upstream = factory.UpstreamSocket;
        await socket.SendTextAsync(Start);
        var request = await ReceiveAsync(upstream, "session.update");
        Assert.Equal("wss://workspace.cn-beijing.maas.aliyuncs.com/api-ws/v1/realtime?model=qwen3.8-livetranslate-flash-realtime",
            factory.Endpoint?.AbsoluteUri);
        var session = request.GetProperty("session");
        Assert.Equal("audio", Assert.Single(session.GetProperty("input_modalities").EnumerateArray()).GetString());
        Assert.Equal("text", Assert.Single(session.GetProperty("output_modalities").EnumerateArray()).GetString());
        Assert.Equal("zh", session.GetProperty("translation").GetProperty("language").GetString());
        Assert.Equal(16000, session.GetProperty("audio").GetProperty("input").GetProperty("format").GetProperty("sample_rate").GetInt32());
        var detection = session.GetProperty("audio").GetProperty("input").GetProperty("turn_detection");
        Assert.Equal("server_vad", detection.GetProperty("type").GetString());
        Assert.Equal(200, detection.GetProperty("silence_duration_ms").GetInt32());
        Assert.False(session.TryGetProperty("turn_detection", out _));
        Assert.False(session.GetProperty("audio").TryGetProperty("output", out _));
        await upstream.SendTextAsync("""{"type":"session.created","session":{"output_modalities":["text","audio"]}}""");
        await upstream.SendTextAsync(Updated);
        var ready = await ReceiveAsync(socket, "ready");
        Assert.Equal("zh", ready.GetProperty("targetLanguage").GetString());

        using var busy = await http.GetAsync("/v1/asr");
        Assert.Equal(HttpStatusCode.TooManyRequests, busy.StatusCode);
        Assert.Contains("speech_busy", await busy.Content.ReadAsStringAsync());
        byte[] pcm = [1, 2, 3, 4];
        await socket.SendBinaryAsync(pcm);
        var append = await ReceiveAsync(upstream, "input_audio_buffer.append");
        Assert.Equal(pcm, append.GetProperty("audio").GetBytesFromBase64());

        await upstream.SendTextFragmentAsync("""{"type":"conversation.item.input_audio_transcription.delta","item_id":"s1",""", false);
        await upstream.SendTextFragmentAsync("\"delta\":\"Blue\"}", true);
        await CaptionAsync(socket, 1, "Blue", "", false);
        await upstream.SendTextAsync("""{"type":"response.text.delta","item_id":"t1","delta":"蓝"}""");
        await upstream.SendTextAsync("""{"type":"conversation.item.created","previous_item_id":"s1","item":{"role":"assistant","id":"t1"}}""");
        await CaptionAsync(socket, 1, "Blue", "蓝", false);
        await socket.SendTextAsync("""{"type":"stop"}""");
        await ReceiveAsync(upstream, "session.finish");
        await upstream.SendTextAsync("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"s1","transcript":"Blue skies."}""");
        await CaptionAsync(socket, 1, "Blue skies.", "蓝", false);
        await upstream.SendTextAsync("""{"type":"response.text.done","item_id":"t1","text":"蓝天。"}""");
        await CaptionAsync(socket, 1, "Blue skies.", "蓝天。", true);
        await upstream.SendTextAsync("""{"type":"session.finished"}""");
        await ReceiveAsync(socket, "usage");
        await ReceiveAsync(socket, "finished");
        // 收到结束确认就应能立即再进闸门，不能要求用户等旧 WebSocket 关闭。
        using var next = await http.GetAsync(Path);
        Assert.Equal(HttpStatusCode.BadRequest, next.StatusCode);
        Assert.Empty(factory.Upstream.Calls);
    }

    [Theory]
    [InlineData("en")]
    [InlineData("ja")]
    [InlineData("yue")]
    [InlineData("nb")]
    [InlineData("fr")]
    public async Task Live_target_is_confirmed_in_both_directions_without_constraining_the_source(string target)
    {
        using var factory = new LiveFactory();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Free);
        using var upstream = factory.UpstreamSocket;
        using var socket = await ConnectAsync(factory, http);
        await socket.SendTextAsync(JsonSerializer.Serialize(new { type = "start", sampleRate = 16000, targetLanguage = target }));
        var session = (await ReceiveAsync(upstream, "session.update")).GetProperty("session");
        Assert.Equal(target, session.GetProperty("translation").GetProperty("language").GetString());
        Assert.Equal("text", Assert.Single(session.GetProperty("output_modalities").EnumerateArray()).GetString());
        Assert.False(session.GetProperty("audio").GetProperty("input").TryGetProperty("language", out _));
        Assert.False(session.TryGetProperty("input_audio_transcription", out _));
        await upstream.SendTextAsync(JsonSerializer.Serialize(new
        {
            type = "session.updated",
            session = new { output_modalities = new[] { "text" }, translation = new { language = target } }
        }));
        var ready = await ReceiveAsync(socket, "ready");
        Assert.Equal(target, ready.GetProperty("targetLanguage").GetString());
        await socket.SendBinaryAsync(new byte[320]);
        await ReceiveAsync(upstream, "input_audio_buffer.append");
        await socket.SendTextAsync("""{"type":"stop"}""");
        await ReceiveAsync(upstream, "session.finish");
        await upstream.SendTextAsync("""{"type":"session.finished"}""");
        await ReceiveAsync(socket, "finished");
    }

    [Theory]
    [InlineData("null")]
    [InlineData("17")]
    [InlineData("\"\"")]
    [InlineData("\"auto\"")]
    [InlineData("\"no\"")]
    [InlineData("\"en-US\"")]
    public async Task Explicit_invalid_target_is_rejected_before_connecting_to_the_model(string raw)
    {
        using var factory = new LiveFactory();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Free);
        using var socket = await ConnectAsync(factory, http);
        await socket.SendTextAsync($$"""{"type":"start","sampleRate":16000,"targetLanguage":{{raw}}}""");
        await ReceiveAsync(socket, "error");
        Assert.Null(factory.Endpoint);
        Assert.Equal(0, factory.Services.GetRequiredService<AccountStore>().ReadTodayCostMicros(GatewayBuckets.FreeSpeech));
    }

    [Theory]
    [InlineData(Updated)]
    [InlineData("""{"type":"session.updated","session":{"output_modalities":["text"]}}""")]
    public async Task A_non_chinese_target_must_not_silently_fall_back_to_chinese(string response)
    {
        using var factory = new LiveFactory();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Free);
        using var upstream = factory.UpstreamSocket;
        using var socket = await ConnectAsync(factory, http);
        await socket.SendTextAsync("""{"type":"start","sampleRate":16000,"targetLanguage":"es"}""");
        await ReceiveAsync(upstream, "session.update");
        await upstream.SendTextAsync(response);
        await ReceiveAsync(socket, "error");
        Assert.Equal(0, factory.Services.GetRequiredService<AccountStore>().ReadTodayCostMicros(GatewayBuckets.FreeSpeech));
    }

    [Fact]
    public async Task A_continuous_turn_keeps_its_full_text_but_starts_a_fresh_bilingual_cue_on_the_next_delta()
    {
        using var factory = new LiveFactory();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Free);
        using var upstream = factory.UpstreamSocket;
        using var socket = await ReadyAsync(factory, http);
        await upstream.SendTextAsync("""{"type":"conversation.item.created","previous_item_id":"a","item":{"role":"assistant","id":"b"}}""");
        await upstream.SendTextAsync("""{"type":"conversation.item.input_audio_transcription.delta","item_id":"a","delta":"It rains " }""");
        await CaptionAsync(socket, 1, "It rains ", "", false);
        await upstream.SendTextAsync("""{"type":"response.text.delta","item_id":"b","delta":"下雨了"}""");
        await CaptionAsync(socket, 1, "It rains ", "下雨了", false);

        // 分段本身不画空行，也不能提前定稿。新片只来了原文时，不能重复上一片的译文。
        const string boundary = """{"type":"response.inference_unit_finished","event_id":"edge","item_id":"b"}""";
        await upstream.SendTextAsync(boundary);
        await upstream.SendTextAsync("""{"type":"conversation.item.input_audio_transcription.delta","item_id":"a","delta":"again"}""");
        var next = await CaptionAsync(socket, 1, "It rains again", "下雨了", false);
        AssertCue(next, "again", "");
        await upstream.SendTextAsync(boundary);
        await upstream.SendTextAsync("""{"type":"response.text.delta","item_id":"b","delta":"，又下了"}""");
        AssertCue(await CaptionAsync(socket, 1, "It rains again", "下雨了，又下了", false), "again", "，又下了");
        await upstream.SendTextAsync("""{"type":"response.inference_unit_finished","item_id":"b"}""");
        await upstream.SendTextAsync("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"a","transcript":"It rains again."}""");
        AssertCue(await CaptionAsync(socket, 1, "It rains again.", "下雨了，又下了", false), "again.", "，又下了");
        await upstream.SendTextAsync("""{"type":"response.text.done","item_id":"b","text":"下雨了，又下了。"}""");
        AssertCue(await CaptionAsync(socket, 1, "It rains again.", "下雨了，又下了。", true), "again.", "，又下了。");
    }

    private static void AssertCue(JsonElement frame, string source, string target)
    {
        Assert.True(frame.TryGetProperty("sourceStart", out var a), "Missing current source offset.");
        Assert.True(frame.TryGetProperty("targetStart", out var b), "Missing current translation offset.");
        Assert.Equal(source, frame.GetProperty("text").GetString()?[a.GetInt32()..]);
        Assert.Equal(target, frame.GetProperty("target").GetString()?[b.GetInt32()..]);
    }

    [Fact]
    public async Task Unit_hints_only_affect_the_paired_item_and_revisions_can_shift_the_current_cue()
    {
        using var factory = new LiveFactory();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Free);
        using var upstream = factory.UpstreamSocket;
        using var socket = await ReadyAsync(factory, http);
        await upstream.SendTextAsync("""{"type":"conversation.item.created","previous_item_id":"s","item":{"role":"assistant","id":"t"}}""");
        await upstream.SendTextAsync("""{"type":"conversation.item.input_audio_transcription.delta","item_id":"s","delta":"Shore "}""");
        await CaptionAsync(socket, 1, "Shore ", "", false);
        await upstream.SendTextAsync("""{"type":"response.inference_unit_finished","item_id":"t"}""");
        await upstream.SendTextAsync("""{"type":"response.text.delta","item_id":"t","delta":"岸。"}""");
        AssertCue(await CaptionAsync(socket, 1, "Shore ", "岸。", false), "Shore ", "岸。");
        await upstream.SendTextAsync("""{"type":"response.inference_unit_finished","item_id":"other"}""");
        await upstream.SendTextAsync("""{"type":"conversation.item.input_audio_transcription.delta","item_id":"s","delta":"road. "}""");
        AssertCue(await CaptionAsync(socket, 1, "Shore road. ", "岸。", false), "Shore road. ", "岸。");
        await upstream.SendTextAsync("""{"type":"response.inference_unit_finished","item_id":"t"}""");
        await upstream.SendTextAsync("""{"type":"response.text.delta","item_id":"t","delta":"左转。"}""");
        AssertCue(await CaptionAsync(socket, 1, "Shore road. ", "岸。左转。", false), "", "左转。");
        await upstream.SendTextAsync("""{"type":"conversation.item.input_audio_transcription.delta","item_id":"s","delta":"Left."}""");
        AssertCue(await CaptionAsync(socket, 1, "Shore road. Left.", "岸。左转。", false), "Left.", "左转。");
        await upstream.SendTextAsync("""{"type":"response.text.done","item_id":"t","text":"海滨路。左转。"}""");
        AssertCue(await CaptionAsync(socket, 1, "Shore road. Left.", "海滨路。左转。", false), "Left.", "左转。");
        await upstream.SendTextAsync("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"s","transcript":"Go left."}""");
        AssertCue(await CaptionAsync(socket, 1, "Go left.", "海滨路。左转。", true), "Go left.", "左转。");
    }

    [Fact]
    public async Task Interleaved_items_and_replayed_deltas_stay_with_their_own_speaker()
    {
        using var factory = new LiveFactory();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Free);
        using var upstream = factory.UpstreamSocket;
        using var socket = await ReadyAsync(factory, http);
        await upstream.SendTextAsync("""{"type":"input_audio_buffer.speech_started","item_id":"a"}""");
        await upstream.SendTextAsync("""{"type":"input_audio_buffer.speech_started","item_id":"b"}""");
        await upstream.SendTextAsync("""{"type":"conversation.item.created","previous_item_id":"b","item":{"role":"assistant","id":"y"}}""");
        const string delta = """{"event_id":"unique","type":"response.text.delta","item_id":"y","delta":"走"}""";
        await upstream.SendTextAsync(delta);
        await CaptionAsync(socket, 2, "", "走", false);
        await upstream.SendTextAsync(delta);
        await upstream.SendTextAsync("""{"event_id":"another","type":"response.text.delta","item_id":"y","delta":"走"}""");
        await CaptionAsync(socket, 2, "", "走走", false);
        await upstream.SendTextAsync("""{"type":"conversation.item.input_audio_transcription.delta","item_id":"a","delta":"I"}""");
        await CaptionAsync(socket, 1, "I", "", false);
        await upstream.SendTextAsync("""{"type":"conversation.item.input_audio_transcription.delta","item_id":"a","delta":" see"}""");
        await CaptionAsync(socket, 1, "I see", "", false);
        await upstream.SendTextAsync("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"b","transcript":"Go."}""");
        await CaptionAsync(socket, 2, "Go.", "走走", false);
        await upstream.SendTextAsync("""{"type":"response.done","response":{"status":"completed","output":[{"id":"y","content":[{"type":"text","text":"走。"}]}]}}""");
        await CaptionAsync(socket, 2, "Go.", "走。", true);
        await upstream.SendTextAsync("""{"type":"response.text.delta","item_id":"y","delta":"!"}""");
        await upstream.SendTextAsync("""{"type":"conversation.item.input_audio_transcription.delta","item_id":"b","delta":"!"}""");
        await upstream.SendTextAsync("""{"type":"conversation.item.created","previous_item_id":"a","item":{"role":"assistant","id":"x"}}""");
        await upstream.SendTextAsync("""{"type":"response.text.done","item_id":"x","text":"我明白了。"}""");
        await CaptionAsync(socket, 1, "I see", "我明白了。", false);
        await upstream.SendTextAsync("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"a","transcript":"I see."}""");
        await CaptionAsync(socket, 1, "I see.", "我明白了。", true);
    }

    [Fact]
    public async Task A_batched_response_finishes_each_paired_sentence_once_in_output_order()
    {
        using var factory = new LiveFactory();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Free);
        using var upstream = factory.UpstreamSocket;
        using var socket = await ReadyAsync(factory, http);
        await upstream.SendTextAsync("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"a","transcript":"Near."}""");
        await CaptionAsync(socket, 1, "Near.", "", false);
        await upstream.SendTextAsync("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"b","transcript":"Far."}""");
        await CaptionAsync(socket, 2, "Far.", "", false);
        await upstream.SendTextAsync("""{"type":"conversation.item.created","previous_item_id":"a","item":{"role":"assistant","id":"x"}}""");
        await upstream.SendTextAsync("""{"type":"conversation.item.created","previous_item_id":"b","item":{"role":"assistant","id":"y"}}""");
        const string batch = """
            {"type":"response.done","response":{"status":"completed","output":[
                {"id":"y","content":[{"type":"text","text":"远"},{"type":"text","text":"。"}]},
                {"id":"x","content":[{"type":"text","text":"近。"}]}
            ]}}
            """;
        await upstream.SendTextAsync(batch);
        await CaptionAsync(socket, 2, "Far.", "远。", true);
        await CaptionAsync(socket, 1, "Near.", "近。", true);

        // 用下一句作顺序标记，重播没有事件号的终稿也不能重复发字幕或占用新句号。
        await upstream.SendTextAsync(batch);
        await upstream.SendTextAsync("""{"type":"conversation.item.input_audio_transcription.delta","item_id":"c","delta":"Here"}""");
        await CaptionAsync(socket, 3, "Here", "", false);
    }

    [Fact]
    public async Task Conflicting_pairing_ends_the_session_before_another_speakers_caption_can_leak()
    {
        using var factory = new LiveFactory();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Free);
        using var upstream = factory.UpstreamSocket;
        using var socket = await ReadyAsync(factory, http);
        await upstream.SendTextAsync("""{"type":"conversation.item.created","previous_item_id":"a","item":{"role":"assistant","id":"x"}}""");
        await upstream.SendTextAsync("""{"type":"response.text.delta","item_id":"x","delta":"早上好"}""");
        await CaptionAsync(socket, 1, "", "早上好", false);
        await upstream.SendTextAsync("""{"type":"conversation.item.created","previous_item_id":"b","item":{"role":"assistant","id":"x"}}""");
        var error = await ReceiveAsync(socket, "error");
        Assert.Equal("live_failed", error.GetProperty("code").GetString());
        using var next = await http.GetAsync(Path);
        Assert.Equal(HttpStatusCode.BadRequest, next.StatusCode);
    }

    [Theory]
    [InlineData("""{"type":"session.updated","session":{"output_modalities":["text","audio"]}}""")]
    [InlineData("""{"type":"session.updated","session":{"output_modalities":["text"],"translation":{"language":"fr"}}}""")]
    [InlineData("""{"type":"session.updated","session":{}}""")]
    [InlineData("""{"type":"error","error":{"message":"qa-private-details"}}""")]
    public async Task Unsafe_handshake_cannot_start_capture_or_leak_upstream_details(string reply)
    {
        using var factory = new LiveFactory();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Free);
        using var upstream = factory.UpstreamSocket;
        using var socket = await ConnectAsync(factory, http);
        await socket.SendTextAsync(Start);
        await ReceiveAsync(upstream, "session.update");
        await upstream.SendTextAsync(reply);
        var error = await ReceiveAsync(socket, "error");
        Assert.DoesNotContain("qa-private", error.ToString());
        Assert.Equal(0, factory.Services.GetRequiredService<AccountStore>().ReadTodayCostMicros(GatewayBuckets.FreeSpeech));
    }

    [Theory]
    [InlineData("""{"type":"response.audio.delta","delta":"qa-secret"}""")]
    [InlineData("""{"type":"response.created","response":{"modalities":["text","audio"]}}""")]
    [InlineData("""{"type":"session.updated","session":{"output_modalities":["text"],"translation":{"language":"de"}}}""")]
    [InlineData("""{"type":"session.updated","session":{"output_modalities":["text","audio"]}}""")]
    [InlineData("""{"type":"conversation.item.input_audio_transcription.failed","item_id":"b","error":{"message":"qa-secret"}}""")]
    [InlineData("""{"type":"error","error":{"message":"qa-secret"}}""")]
    [InlineData("""{"type":"response.done","response":{"status":"failed"}}""")]
    [InlineData("not-json")]
    public async Task Unexpected_voice_and_upstream_failures_only_report_a_safe_error(string frame)
    {
        using var factory = new LiveFactory();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Free);
        using var upstream = factory.UpstreamSocket;
        using var socket = await ReadyAsync(factory, http);
        await upstream.SendTextAsync(frame);
        var error = await ReceiveAsync(socket, "error");
        Assert.DoesNotContain("qa-secret", error.ToString());
    }

    [Fact]
    public async Task Invalid_sample_rate_cannot_create_a_billable_connection()
    {
        using var factory = new LiveFactory();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Free);
        using var socket = await ConnectAsync(factory, http);
        await socket.SendTextAsync("""{"type":"start","sampleRate":48000}""");
        await ReceiveAsync(socket, "error");
        Assert.Null(factory.Endpoint);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_client_cannot_override_the_model_or_inject_non_pcm_data(bool command)
    {
        using var factory = new LiveFactory();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Free);
        using var upstream = factory.UpstreamSocket;
        using var socket = await ReadyAsync(factory, http);
        if (command)
            await socket.SendTextAsync("""{"type":"session.update","session":{"output_modalities":["audio"]}}""");
        else
            await socket.SendBinaryAsync([1, 2, 3]);
        await ReceiveAsync(socket, "error");
        var usage = await http.GetFromJsonAsync<JsonElement>("/api/v1/account/usage");
        Assert.Equal(0, usage.GetProperty("usedMonthlyChars").GetInt32());
    }

    [Fact]
    public async Task Silence_without_translated_items_or_usage_is_not_billed()
    {
        using var factory = new LiveFactory();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Free);
        using var upstream = factory.UpstreamSocket;
        using var socket = await ReadyAsync(factory, http);
        await socket.SendBinaryAsync(new byte[3200]);
        await ReceiveAsync(upstream, "input_audio_buffer.append");
        await socket.SendTextAsync("""{"type":"stop"}""");
        await ReceiveAsync(upstream, "session.finish");
        await upstream.SendTextAsync("""{"type":"session.finished"}""");
        await ReceiveAsync(socket, "finished");
        var usage = await http.GetFromJsonAsync<JsonElement>("/api/v1/account/usage");
        Assert.Equal(0, usage.GetProperty("usedMonthlyChars").GetInt32());
    }

    [Fact]
    public async Task Disconnect_without_usage_only_charges_the_duration_actually_sent()
    {
        using var factory = new LiveFactory();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Free);
        using var upstream = factory.UpstreamSocket;
        using var socket = await ReadyAsync(factory, http);
        for (var i = 0; i < 6; i++)
        {
            await socket.SendBinaryAsync(new byte[32000]);
            await ReceiveAsync(upstream, "input_audio_buffer.append");
        }
        upstream.Abort();
        Assert.Equal(6, (await ReceiveAsync(socket, "usage")).GetProperty("seconds").GetInt32());
        await ReceiveAsync(socket, "error");
        var usage = await http.GetFromJsonAsync<JsonElement>("/api/v1/account/usage");
        Assert.Equal(120, usage.GetProperty("usedMonthlyChars").GetInt32());
        using var next = await http.GetAsync(Path);
        Assert.Equal(HttpStatusCode.BadRequest, next.StatusCode);
    }

    [Fact]
    public async Task The_audio_limit_is_enforced_even_if_a_client_sends_faster_than_real_time()
    {
        using var factory = new LiveFactory(maxSeconds: 5);
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Free);
        using var upstream = factory.UpstreamSocket;
        using var socket = await ReadyAsync(factory, http);
        var sent = 0;
        for (var i = 0; i < 4; i++)
        {
            await socket.SendBinaryAsync(new byte[44000]);
            sent += (await ReceiveAsync(upstream, "input_audio_buffer.append")).GetProperty("audio").GetBytesFromBase64().Length;
        }
        Assert.Equal(5 * 32000, sent);
        await ReceiveAsync(upstream, "session.finish");
        await upstream.SendTextAsync("""{"type":"response.done","response":{"usage":{"input_tokens_details":{"audio_tokens":84},"output_tokens":15}}}""");
        await upstream.SendTextAsync("""{"type":"session.finished"}""");
        Assert.Equal(5, (await ReceiveAsync(socket, "usage")).GetProperty("seconds").GetInt32());
        Assert.Equal("session_limit", (await ReceiveAsync(socket, "error")).GetProperty("code").GetString());
        var usage = await http.GetFromJsonAsync<JsonElement>("/api/v1/account/usage");
        Assert.Equal(100, usage.GetProperty("usedMonthlyChars").GetInt32());
    }

    [Fact]
    public async Task Missing_finish_acknowledgement_is_bounded_and_releases_the_session()
    {
        using var factory = new LiveFactory();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Free);
        using var upstream = factory.UpstreamSocket;
        using var socket = await ReadyAsync(factory, http);
        await socket.SendTextAsync("""{"type":"stop"}""");
        await ReceiveAsync(upstream, "session.finish");
        await ReceiveAsync(socket, "error");
        using var next = await http.GetAsync(Path);
        Assert.Equal(HttpStatusCode.BadRequest, next.StatusCode);
    }

    [Fact]
    public async Task Cumulative_tokens_are_not_added_twice_or_counted_as_a_second_translation()
    {
        using var factory = new LiveFactory();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Free);
        using var upstream = factory.UpstreamSocket;
        using var socket = await ReadyAsync(factory, http);
        for (var i = 0; i < 6; i++)
        {
            await socket.SendBinaryAsync(new byte[32000]);
            await ReceiveAsync(upstream, "input_audio_buffer.append");
        }
        const string first = """{"type":"response.done","response":{"usage":{"input_tokens":99,"input_tokens_details":{"audio_tokens":14},"output_tokens_details":{"text_tokens":3}}}}""";
        await upstream.SendTextAsync(first);
        Assert.Equal(2, (await ReceiveAsync(socket, "usage")).GetProperty("seconds").GetInt32());
        await upstream.SendTextAsync(first);
        await upstream.SendTextAsync("""{"type":"response.done","response":{"usage":{"input_tokens_details":{"audio_tokens":42},"output_tokens":9}}}""");
        Assert.Equal(6, (await ReceiveAsync(socket, "usage")).GetProperty("seconds").GetInt32());
        await socket.SendTextAsync("""{"type":"stop"}""");
        await ReceiveAsync(upstream, "session.finish");
        await upstream.SendTextAsync("""{"type":"session.finished"}""");
        await ReceiveAsync(socket, "finished");
        var store = factory.Services.GetRequiredService<AccountStore>();
        Assert.Equal(42 * 2 + 9 * 3, store.ReadTodayCostMicros(GatewayBuckets.FreeSpeech));
        var usage = await http.GetFromJsonAsync<JsonElement>("/api/v1/account/usage");
        Assert.Equal(6 * 20, usage.GetProperty("usedMonthlyChars").GetInt32());
        Assert.Empty(factory.Upstream.Calls);
    }

    [Fact]
    public async Task Exhausting_the_free_speech_budget_does_not_block_an_active_members_speech()
    {
        using var factory = new LiveFactory(dailyBudgetMicros: 100);
        using var free = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Free);
        using var member = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Light);
        member.DefaultRequestHeaders.Add("X-FT-Speech-Terms", "2");
        using var expired = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Light);
        var account = await expired.GetFromJsonAsync<AccountDto>("/api/v1/account/me");
        var store = factory.Services.GetRequiredService<AccountStore>();
        var now = factory.Services.GetRequiredService<ServerDatabase>().NowUnix;
        Assert.True(store.SetPlan(account!.Id, PlanTier.Light, now - 1));

        await CompleteBillableSessionAsync(factory, free);
        foreach (var path in new[] { Path, "/v1/asr" })
        {
            using var exhausted = await free.GetAsync(path);
            Assert.Equal(HttpStatusCode.TooManyRequests, exhausted.StatusCode);
            Assert.Equal("budget_exhausted", (await exhausted.Content.ReadFromJsonAsync<ErrorResponse>())!.Error);

            using var admitted = await member.GetAsync(path);
            Assert.Equal(HttpStatusCode.BadRequest, admitted.StatusCode);

            using var noLongerMember = await expired.GetAsync(path);
            Assert.Equal(HttpStatusCode.TooManyRequests, noLongerMember.StatusCode);
            Assert.Equal("budget_exhausted", (await noLongerMember.Content.ReadFromJsonAsync<ErrorResponse>())!.Error);
        }
    }

    [Fact]
    public async Task Member_speech_counts_towards_the_monthly_quota_but_not_the_free_budget()
    {
        using var factory = new LiveFactory(dailyBudgetMicros: 100);
        using var member = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Light);
        member.DefaultRequestHeaders.Add("X-FT-Speech-Terms", "2");
        using var free = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Free);
        var account = await member.GetFromJsonAsync<AccountDto>("/api/v1/account/me");
        var store = factory.Services.GetRequiredService<AccountStore>();
        var device = Assert.Single(store.ListDevices(account!.Id));
        var now = factory.Services.GetRequiredService<ServerDatabase>().NowUnix;
        Assert.True(store.RecordUsage(account.Id, device.Id, Plans.LightMonthlyChars - 750,
            "test-history", 0, 0, 999, now, "speech"));

        await CompleteBillableSessionAsync(factory, member, expectedRate: 150);

        var usage = await member.GetFromJsonAsync<JsonElement>("/api/v1/account/usage");
        Assert.Equal(Plans.LightMonthlyChars, usage.GetProperty("usedMonthlyChars").GetInt32());
        foreach (var path in new[] { Path, "/v1/asr" })
        {
            using var exhausted = await member.GetAsync(path);
            Assert.Equal(HttpStatusCode.TooManyRequests, exhausted.StatusCode);
            Assert.Equal("monthly_quota_exhausted", Assert.Single(exhausted.Headers.GetValues("X-FT-Quota-Reason")));
            using var unaffected = await free.GetAsync(path);
            Assert.Equal(HttpStatusCode.BadRequest, unaffected.StatusCode);
        }

        using var admin = new HttpRequestMessage(HttpMethod.Get, "/api/v1/admin/usage?days=1");
        admin.Headers.Add(AdminEndpoints.HeaderName, ServerFactory.AdminToken);
        using var response = await member.SendAsync(admin);
        response.EnsureSuccessStatusCode();
        var dashboard = await response.Content.ReadFromJsonAsync<AdminUsageResponse>();
        Assert.Equal(1099, dashboard!.Total.CostMicros);
        Assert.Contains(dashboard.BySource, row => row.Source == "speech" && row.CostMicros == 999);
        Assert.Contains(dashboard.BySource, row => row.Source == "speech_paid" && row.CostMicros == 100);
        Assert.Contains(dashboard.Buckets, row => row.Source == "speech_free" && row.CostMicros == 0 && row.BudgetMicros == 100);
        Assert.DoesNotContain(dashboard.Buckets, row => row.Source == "speech" || row.Source == "speech_paid");
    }

    [Fact]
    public async Task Five_accounts_hold_the_voice_pool_until_a_session_releases_its_slot()
    {
        using var factory = new LiveFactory();
        var accounts = new List<HttpClient>();
        var sockets = new List<WebSocket>();
        try
        {
            for (var i = 0; i < 6; i++)
            {
                var account = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Light);
                account.DefaultRequestHeaders.Add("X-FT-Speech-Terms", "2");
                accounts.Add(account);
            }

            // 升级后尚未发 start 的连接也占位，不能靠拖慢握手挤入第六路。
            sockets.Add(await ReadyAsync(factory, accounts[0]));
            foreach (var account in accounts.Skip(1).Take(4)) sockets.Add(await ConnectAsync(factory, account));
            foreach (var route in new[] { Path, "/v1/asr", "/v1/asr/standard" })
            {
                using var busy = await accounts[5].GetAsync(route);
                Assert.Equal(HttpStatusCode.TooManyRequests, busy.StatusCode);
                Assert.Contains("speech_capacity", await busy.Content.ReadAsStringAsync());
            }

            using var sameUser = await accounts[0].GetAsync(Path);
            Assert.Contains("speech_busy", await sameUser.Content.ReadAsStringAsync());
            await sockets[0].SendTextAsync("""{"type":"stop"}""");
            await ReceiveAsync(factory.UpstreamSocket, "session.finish");
            await factory.UpstreamSocket.SendTextAsync("""{"type":"session.finished"}""");
            await ReceiveAsync(sockets[0], "finished");
            using var next = await accounts[5].GetAsync(Path);
            Assert.Equal(HttpStatusCode.BadRequest, next.StatusCode);
        }
        finally
        {
            foreach (var socket in sockets) socket.Dispose();
            foreach (var account in accounts) account.Dispose();
        }
    }

    private static async Task CompleteBillableSessionAsync(LiveFactory factory, HttpClient http, int seconds = 5, int? expectedRate = null)
    {
        using var upstream = factory.UpstreamSocket;
        using var socket = await ReadyAsync(factory, http, expectedRate);
        await socket.SendBinaryAsync(new byte[32000]);
        await ReceiveAsync(upstream, "input_audio_buffer.append");
        await upstream.SendTextAsync(JsonSerializer.Serialize(new
        {
            type = "response.done",
            response = new { usage = new { input_tokens_details = new { audio_tokens = seconds * 7 }, output_tokens = 10 } }
        }));
        Assert.Equal(seconds, (await ReceiveAsync(socket, "usage")).GetProperty("seconds").GetInt32());
        await socket.SendTextAsync("""{"type":"stop"}""");
        await ReceiveAsync(upstream, "session.finish");
        await upstream.SendTextAsync("""{"type":"session.finished"}""");
        await ReceiveAsync(socket, "finished");
    }

    private static async Task<WebSocket> ConnectAsync(LiveFactory factory, HttpClient client, string path = Path)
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

    private static async Task<WebSocket> ReadyAsync(LiveFactory factory, HttpClient client, int? expectedRate = null)
    {
        var socket = await ConnectAsync(factory, client);
        await socket.SendTextAsync(Start);
        await ReceiveAsync(factory.UpstreamSocket, "session.update");
        await factory.UpstreamSocket.SendTextAsync(Updated);
        var ready = await ReceiveAsync(socket, "ready");
        if (expectedRate is { } rate) Assert.Equal(rate, ready.GetProperty("charsPerSecond").GetInt32());
        return socket;
    }

    private static async Task<JsonElement> ReceiveAsync(WebSocket socket, string type)
    {
        var text = await socket.ReceiveTextAsync().WaitAsync(TimeSpan.FromSeconds(5));
        var result = JsonSerializer.Deserialize<JsonElement>(text);
        Assert.Equal(type, result.GetProperty("type").GetString());
        return result;
    }

    private static async Task<JsonElement> CaptionAsync(WebSocket socket, int id, string source, string target, bool final)
    {
        var frame = await ReceiveAsync(socket, "caption");
        Assert.Equal(id, frame.GetProperty("id").GetInt32());
        Assert.Equal(source, frame.GetProperty("text").GetString());
        Assert.Equal(target, frame.GetProperty("target").GetString());
        Assert.Equal(final, frame.GetProperty("final").GetBoolean());
        return frame;
    }

    private sealed class LiveFactory(string workspace = "workspace", string rate = "2", int maxSeconds = 30, int dailyBudgetMicros = 2_000_000, bool withCheckout = false)
        : SpeechGatewayFactory, ILiveTranslationConnector, IStandardSpeechConnector
    {
        private readonly (FakeWebSocket Model, FakeWebSocket Gateway) _pair = FakeWebSocket.CreatePair();

        private (FakeWebSocket Model, FakeWebSocket Gateway) _standard = FakeWebSocket.CreatePair();
        protected override int QuotaCharsPerSecond => withCheckout ? 50 : 20;
        private readonly string _qr = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "ft-voice-" + Guid.NewGuid().ToString("N") + ".png");
        public FakeWebSocket StandardSocket => _standard.Model;

        internal void PrepareNextStandardSession() => _standard = FakeWebSocket.CreatePair();
        public FakeWebSocket UpstreamSocket => _pair.Model;
        public Uri? Endpoint { get; private set; }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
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

        public Task<WebSocket> ConnectAsync(Uri endpoint, string apiKey, CancellationToken ct)
        {
            Endpoint = endpoint;
            Assert.Equal(UpstreamKey, apiKey);
            return Task.FromResult<WebSocket>(_pair.Gateway);
        }
    }
}
