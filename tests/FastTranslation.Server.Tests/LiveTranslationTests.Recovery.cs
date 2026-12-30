using System.Net.WebSockets;
using System.Text.Json;
using FastTranslation.Server.Domain;
using FastTranslation.Server.Gateway;
using Xunit;

namespace FastTranslation.Server.Tests;

public sealed partial class LiveTranslationSwitchTests
{
    [Fact]
    public void Recovery_does_not_pump_the_gain_near_the_threshold_and_exits_on_clear_speech()
    {
        var focus = new LiveSpeechFocus();
        focus.Process(Tone(12000, 4000), null);
        focus.Process(new byte[12800], null);
        focus.Process(Tone(4500, 6000)[..6400], null);
        var borderline = Tone(2600, 6000);
        focus.Process(borderline, null);
        Assert.True(Amplitude(borderline, 80) < 900);
        var clean = Tone(0, 6000);
        focus.Process(clean, null);
        Assert.Equal(Tone(0, 6000)[8000..], clean[8000..]);
    }

    [Fact]
    public async Task A_normal_pause_between_clear_speakers_does_not_force_the_recovery_filter()
    {
        var factory = await FreshFactoryAsync();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Free);
        using var upstream = factory.UpstreamSocket;
        using var socket = await ReadyAsync(factory, http);
        await ForwardAsync(socket, upstream, Tone(0, 6000));
        await ForwardAsync(socket, upstream, new byte[12800]);
        var next = Tone(4500, 6000);
        Assert.Equal(next, await ForwardAsync(socket, upstream, next));
        await FinishLiveAsync(socket, upstream, 0);
    }

    [Fact]
    public async Task A_clear_gap_disarms_the_old_mix_and_protects_the_next_onset_without_waiting_for_VAD()
    {
        var factory = await FreshFactoryAsync();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Free);
        using var upstream = factory.UpstreamSocket;
        using var socket = await ReadyAsync(factory, http);
        await ForwardAsync(socket, upstream, Tone(12000, 4000));
        var silence = new byte[12800];
        Assert.Equal(silence, await ForwardAsync(socket, upstream, silence));

        var mixed = Tone(4500, 6000);
        var first = await ForwardAsync(socket, upstream, mixed);
        Assert.True(Amplitude(first, 80) < 1600);
        Assert.InRange(Amplitude(first, 1200), 10800, 13200);
        await ForwardAsync(socket, upstream, mixed);
        await ForwardAsync(socket, upstream, mixed);
        Assert.Equal(mixed, await ForwardAsync(socket, upstream, mixed));
        await FinishLiveAsync(socket, upstream, 0);
    }

    [Fact]
    public async Task A_short_empty_turn_does_not_restart_the_four_second_wait_for_the_next_voice()
    {
        var factory = await FreshFactoryAsync();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Free);
        using var upstream = factory.UpstreamSocket;
        using var socket = await ReadyAsync(factory, http);
        var mixed = Tone(4500, 6000);
        Assert.Equal(mixed, await ForwardAsync(socket, upstream, mixed));
        await EmptyTurnAsync(upstream);
        await BeginNextAsync(upstream, 1000);
        // 同一连接的用量回执只用来确保上一组事件均已处理。
        await upstream.SendTextAsync("""{"type":"response.done","response":{"usage":{"input_tokens_details":{"audio_tokens":35}}}}""");
        await ReceiveAsync(socket, "usage");
        var recovered = await ForwardAsync(socket, upstream, mixed);
        Assert.True(Amplitude(recovered, 80) < 1600);
        await upstream.SendTextAsync("""{"type":"conversation.item.input_audio_transcription.delta","item_id":"next","delta":"OK"}""");
        await CaptionAsync(socket, 2, "OK", "", false);
        await ForwardAsync(socket, upstream, mixed);
        Assert.Equal(mixed, await ForwardAsync(socket, upstream, mixed));
        await FinishLiveAsync(socket, upstream, 0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Only_the_latest_speakers_first_caption_can_end_recovery_after_speech_stops(bool latest)
    {
        var factory = await FreshFactoryAsync();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Free);
        using var upstream = factory.UpstreamSocket;
        using var socket = await ReadyAsync(factory, http);
        var mixed = Tone(4500, 6000);
        await ForwardAsync(socket, upstream, mixed);
        await EmptyTurnAsync(upstream);
        await BeginNextAsync(upstream, 1000);
        await upstream.SendTextAsync("""{"type":"input_audio_buffer.speech_stopped","item_id":"next","audio_end_ms":1400}""");
        if (!latest)
            await upstream.SendTextAsync("""{"type":"input_audio_buffer.speech_started","item_id":"third","audio_start_ms":1400}""");
        await upstream.SendTextAsync("""{"type":"conversation.item.input_audio_transcription.delta","item_id":"next","delta":"OK"}""");
        await CaptionAsync(socket, 2, "OK", "", false);
        var sent = await ForwardAsync(socket, upstream, mixed);
        if (latest) Assert.Equal(mixed, sent);
        else Assert.True(Amplitude(sent, 80) < 1600);
        await FinishLiveAsync(socket, upstream, 5);
    }

    [Theory]
    [InlineData(400, true, 1000, true)]
    [InlineData(400, true, 1160, true)]
    [InlineData(400, true, 500, false)]
    [InlineData(0, true, 1000, false)]
    [InlineData(400, false, 1000, false)]
    public async Task Only_a_confirmed_cut_separates_the_first_bilingual_unit_after_an_empty_turn(
        int gapMs, bool quiet, int endMs, bool separate)
    {
        var factory = await FreshFactoryAsync();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Free);
        using var upstream = factory.UpstreamSocket;
        using var socket = await ReadyAsync(factory, http);
        var tone = Tone(0, 6000);
        await ForwardAsync(socket, upstream, tone);
        if (gapMs > 0) await ForwardAsync(socket, upstream, quiet ? new byte[gapMs * 32] : tone[..(gapMs * 32)]);
        await EmptyTurnAsync(upstream, endMs);
        await BeginNextAsync(upstream, 1000 + gapMs);
        await upstream.SendTextAsync("""{"type":"conversation.item.input_audio_transcription.delta","item_id":"next","delta":"The lights are "}""");
        await CaptionAsync(socket, 2, "The lights are ", "", false);
        await upstream.SendTextAsync("""{"type":"response.text.delta","item_id":"reply","delta":"灯光"}""");
        await CaptionAsync(socket, 2, "The lights are ", "灯光", false);
        await upstream.SendTextAsync("""{"type":"response.inference_unit_finished","item_id":"reply","event_id":"u"}""");
        await upstream.SendTextAsync("""{"type":"conversation.item.input_audio_transcription.delta","item_id":"next","delta":"Listen!"}""");
        var source = separate ? "The lights are \nListen!" : "The lights are Listen!";
        AssertCue(await CaptionAsync(socket, 2, source, "灯光", false), "Listen!", "");
        await upstream.SendTextAsync("""{"type":"response.text.delta","item_id":"reply","delta":"听！"}""");
        var target = separate ? "灯光\n听！" : "灯光听！";
        AssertCue(await CaptionAsync(socket, 2, source, target, false), "Listen!", "听！");
        await upstream.SendTextAsync("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"next","transcript":"The lights are Listen!"}""");
        await upstream.SendTextAsync("""{"type":"response.text.done","item_id":"reply","text":"灯光听！"}""");
        AssertCue(await CaptionAsync(socket, 2, source, target, true), "Listen!", "听！");
        await FinishLiveAsync(socket, upstream, 5);
    }

    [Fact]
    public async Task A_translated_first_delta_and_a_revised_tail_keep_their_own_utf16_offsets()
    {
        var factory = await FreshFactoryAsync();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Free);
        using var upstream = factory.UpstreamSocket;
        using var socket = await ReadyAsync(factory, http);
        await ForwardAsync(socket, upstream, Tone(0, 6000));
        await ForwardAsync(socket, upstream, new byte[12800]);
        await EmptyTurnAsync(upstream);
        await BeginNextAsync(upstream, 1400);
        await upstream.SendTextAsync("""{"type":"conversation.item.input_audio_transcription.delta","item_id":"next","delta":"🎙 Live "}""");
        await CaptionAsync(socket, 2, "🎙 Live ", "", false);
        await upstream.SendTextAsync("""{"type":"response.text.delta","item_id":"reply","delta":"直播"}""");
        await CaptionAsync(socket, 2, "🎙 Live ", "直播", false);
        const string boundary = """{"type":"response.inference_unit_finished","item_id":"reply","event_id":"u2"}""";
        await upstream.SendTextAsync(boundary);
        await upstream.SendTextAsync("""{"type":"response.text.delta","item_id":"reply","delta":"听"}""");
        var partial = await CaptionAsync(socket, 2, "🎙 Live ", "直播\n听", false);
        AssertCue(partial, "", "听");
        await upstream.SendTextAsync(boundary);
        await upstream.SendTextAsync("""{"type":"conversation.item.input_audio_transcription.delta","item_id":"next","delta":"Listen"}""");
        var paired = await CaptionAsync(socket, 2, "🎙 Live \nListen", "直播\n听", false);
        AssertCue(paired, "Listen", "听");
        Assert.True(paired.GetProperty("targetStart").GetInt32() < partial.GetProperty("target").GetString()!.Length);
        await upstream.SendTextAsync("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"next","transcript":"We Listen"}""");
        AssertCue(await CaptionAsync(socket, 2, "We Listen", "直播\n听", false), "Listen", "听");
        await upstream.SendTextAsync("""{"type":"response.text.done","item_id":"reply","text":"我们听"}""");
        AssertCue(await CaptionAsync(socket, 2, "We Listen", "我们听", true), "Listen", "听");
        await FinishLiveAsync(socket, upstream, 5);
    }

    [Fact]
    public void Late_and_future_empty_receipts_cannot_arm_filtering_and_packet_splits_preserve_the_quiet_clock()
    {
        var focus = new LiveSpeechFocus();
        var clean = Tone(0, 6000);
        focus.Process(clean, null);
        focus.Process(clean, null);
        focus.Process(clean, null);
        focus.EmptyTurnEnded(900);
        focus.EmptyTurnEnded(int.MaxValue);
        var mixed = Tone(4500, 6000);
        focus.Process(mixed, null);
        Assert.Equal(Tone(4500, 6000), mixed);
        var gap = new byte[12800];
        for (var i = 0; i < gap.Length; i += 1280) focus.Process(gap.AsSpan(i, 1280), null);
        Assert.Equal(4000L, focus.QuietStartMs);
    }

    [Fact]
    public void Only_an_explicit_text_part_in_a_completed_response_can_supply_an_empty_final()
    {
        var captions = new LiveCaptionAssembler();
        void Accept(object e) => Assert.Empty(captions.Apply(JsonSerializer.SerializeToElement(e)));
        Accept(new { type = "input_audio_buffer.speech_started", item_id = "one", audio_start_ms = 0 });
        Accept(new { type = "input_audio_buffer.speech_stopped", item_id = "one", audio_end_ms = 1000 });
        Accept(new { type = "conversation.item.created", previous_item_id = "one", item = new { id = "t", role = "assistant" } });
        Accept(new { type = "conversation.item.input_audio_transcription.completed", item_id = "one", transcript = "" });
        void Finish(object part) => Accept(new { type = "response.done", response = new
        {
            status = "completed", output = new[] { new { id = "t", content = new[] { part } } }
        } });
        Finish(new { type = "text" });
        Finish(new { type = "other", text = "" });
        Assert.Null(captions.EmptyTurnEndMs);
        Finish(new { type = "text", text = "" });
        Assert.Equal(1000, captions.EmptyTurnEndMs);
        Accept(new { type = "response.text.delta", item_id = "t", delta = "late" });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Late_punctuation_cannot_move_the_cleared_end_or_hide_the_next_unit(bool sourceFirst)
    {
        var captions = StartSeparatedPair("Live ", "直播");
        LiveCaption Add(bool source, string delta) => captions.Apply(JsonSerializer.SerializeToElement(new
        {
            type = source ? "conversation.item.input_audio_transcription.delta" : "response.text.delta",
            item_id = source ? "two" : "r", delta
        })).Single();
        var cleared = Add(sourceFirst, sourceFirst ? "L" : "听");
        var punctuation = Add(!sourceFirst, sourceFirst ? "，" : ",");
        Assert.Equal(sourceFirst ? cleared.Text : cleared.Target, sourceFirst ? punctuation.Text : punctuation.Target);
        Add(!sourceFirst, sourceFirst ? "听" : "Listen");
        var boundary = new { type = "response.inference_unit_finished", item_id = "r" };
        Assert.Empty(captions.Apply(JsonSerializer.SerializeToElement(boundary)));
        Add(true, " again");
        var next = Add(false, "再来");
        Assert.True(next.SourceStart >= cleared.Text.Length && next.TargetStart >= cleared.Target.Length);
        Assert.Equal(" again", next.Text[next.SourceStart..]);
        Assert.Equal("再来", next.Target[next.TargetStart..]);
    }

    [Theory]
    [InlineData("Go", "走", "!", "！")]
    [InlineData("!", "！", "Go", "走")]
    public void A_cut_never_isolates_punctuation(string first, string translation, string second, string next)
    {
        var captions = StartSeparatedPair(first, translation);
        captions.Apply(JsonSerializer.SerializeToElement(new
        {
            type = "conversation.item.input_audio_transcription.delta", item_id = "two", delta = second
        })).Single();
        var mark = captions.Apply(JsonSerializer.SerializeToElement(new
        {
            type = "response.text.delta", item_id = "r", delta = next
        })).Single();
        Assert.Equal(first + second, mark.Text);
        Assert.Equal(translation + next, mark.Target);
    }

    [Fact]
    public void A_separator_never_retracts_on_the_last_allowed_character_or_weakens_the_raw_limit()
    {
        var captions = StartSeparatedPair("Go", "走");
        LiveCaption Source(string delta) => captions.Apply(JsonSerializer.SerializeToElement(new
        {
            type = "conversation.item.input_audio_transcription.delta", item_id = "two", delta
        })).Single();
        var previous = Source(new string('远', 8189));
        Assert.Equal(8192, previous.Text.Length);
        var target = new { type = "response.text.delta", item_id = "r", delta = new string('远', 8190) };
        var cleared = captions.Apply(JsonSerializer.SerializeToElement(target)).Single();
        Assert.Empty(captions.Apply(JsonSerializer.SerializeToElement(new
        {
            type = "response.inference_unit_finished", item_id = "r"
        })));
        var last = Source("x");
        Assert.Equal(cleared.Text.Length, last.SourceStart);
        Assert.Equal(previous.Text + "x", last.Text);
        var pair = captions.Apply(JsonSerializer.SerializeToElement(new
        {
            type = "response.text.delta", item_id = "r", delta = "末"
        })).Single();
        Assert.Equal(cleared.Target.Length, pair.TargetStart);
        Assert.Equal(cleared.Target + "末", pair.Target);
        Assert.True(JsonSerializer.SerializeToUtf8Bytes(pair).Length < 128 * 1024);
        Assert.Throws<InvalidDataException>(() => Source("!"));
    }

    private static LiveCaptionAssembler StartSeparatedPair(string first, string translation)
    {
        var captions = new LiveCaptionAssembler();
        LiveCaption? Accept(object e) => captions.Apply(JsonSerializer.SerializeToElement(e), 1000).SingleOrDefault();
        Accept(new { type = "input_audio_buffer.speech_started", item_id = "one", audio_start_ms = 0 });
        Accept(new { type = "input_audio_buffer.speech_stopped", item_id = "one", audio_end_ms = 1000 });
        Accept(new { type = "conversation.item.created", previous_item_id = "one", item = new { id = "t", role = "assistant" } });
        Accept(new { type = "conversation.item.input_audio_transcription.completed", item_id = "one", transcript = "" });
        Accept(new { type = "response.text.done", item_id = "t", text = "" });
        Accept(new { type = "input_audio_buffer.speech_started", item_id = "two", audio_start_ms = 1400 });
        Accept(new { type = "conversation.item.created", previous_item_id = "two", item = new { id = "r", role = "assistant" } });
        Accept(new { type = "conversation.item.input_audio_transcription.delta", item_id = "two", delta = first });
        Accept(new { type = "response.text.delta", item_id = "r", delta = translation });
        Accept(new { type = "response.inference_unit_finished", item_id = "r" });
        return captions;
    }

    [Fact]
    public void Late_empty_receipts_cannot_arm_the_new_speakers_onset()
    {
        var captions = new LiveCaptionAssembler();
        void Accept(object e) => Assert.Empty(captions.Apply(JsonSerializer.SerializeToElement(e)));
        Accept(new { type = "input_audio_buffer.speech_started", item_id = "one", audio_start_ms = 0 });
        Accept(new { type = "input_audio_buffer.speech_stopped", item_id = "one", audio_end_ms = 1000 });
        Accept(new { type = "input_audio_buffer.speech_started", item_id = "two", audio_start_ms = 1400 });
        Accept(new { type = "conversation.item.created", previous_item_id = "one", item = new { id = "t", role = "assistant" } });
        Accept(new { type = "conversation.item.input_audio_transcription.completed", item_id = "one", transcript = "" });
        Accept(new { type = "response.text.done", item_id = "t", text = "" });
        Assert.Equal(2, captions.ActiveSpeechNumber);
        Assert.Null(captions.EmptyTurnEndMs);
    }

    private static async Task EmptyTurnAsync(WebSocket upstream, int endMs = 1000)
    {
        await upstream.SendTextAsync("""{"type":"input_audio_buffer.speech_started","item_id":"tail","audio_start_ms":80}""");
        await upstream.SendTextAsync(JsonSerializer.Serialize(new
        {
            type = "input_audio_buffer.speech_stopped", item_id = "tail", audio_end_ms = endMs
        }));
        await upstream.SendTextAsync("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"tail","transcript":""}""");
        await upstream.SendTextAsync("""{"type":"conversation.item.created","item":{"role":"assistant","id":"empty"},"previous_item_id":"tail"}""");
        await upstream.SendTextAsync("""{"type":"response.text.done","item_id":"empty","text":""}""");
    }

    private static async Task BeginNextAsync(WebSocket upstream, int startMs)
    {
        await upstream.SendTextAsync(JsonSerializer.Serialize(new
        {
            type = "input_audio_buffer.speech_started", item_id = "next", audio_start_ms = startMs
        }));
        await upstream.SendTextAsync("""{"type":"conversation.item.created","item":{"role":"assistant","id":"reply"},"previous_item_id":"next"}""");
    }
}
