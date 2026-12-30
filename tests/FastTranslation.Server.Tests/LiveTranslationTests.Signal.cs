using System.Buffers.Binary;
using System.Net.WebSockets;
using System.Text.Json;
using FastTranslation.Server.Domain;
using FastTranslation.Server.Gateway;
using Xunit;

namespace FastTranslation.Server.Tests;

public sealed partial class LiveTranslationSwitchTests
{
    [Theory]
    [InlineData("")]
    [InlineData("前半句")]
    public void A_malformed_part_does_not_finalize_the_other_parts_of_an_output(string prefix)
    {
        var captions = new LiveCaptionAssembler();
        void Accept(object frame) => Assert.Empty(captions.Apply(JsonSerializer.SerializeToElement(frame)));
        Accept(new { type = "input_audio_buffer.speech_started", item_id = "s", audio_start_ms = 6000 });
        Accept(new { type = "input_audio_buffer.speech_stopped", item_id = "s", audio_end_ms = 7000 });
        Accept(new { type = "conversation.item.created", previous_item_id = "s", item = new { id = "t", role = "assistant" } });
        Accept(new { type = "conversation.item.input_audio_transcription.completed", item_id = "s", transcript = "" });
        object[] content = [new { type = "text", text = prefix }, new { type = "text" }];
        var output = new[] { new { id = "t", content } };
        Accept(new { type = "response.done", response = new { output } });
        Assert.Null(captions.EmptyTurnEndMs);
        var valid = new { type = "response.text.done", item_id = "t", text = "完整译文" };
        var caption = Assert.Single(captions.Apply(JsonSerializer.SerializeToElement(valid)));
        Assert.True(caption.Final);
        Assert.Equal("完整译文", caption.Target);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_weak_onset_in_a_large_packet_preserves_the_next_clean_cut(bool withPriorVoice)
    {
        var audio = new LiveAudioBreak();
        var voice = Tone(0, 6000)[..1280];
        var onset = new byte[80 * 32].Concat(SoftRise(10)).ToArray();
        if (withPriorVoice) audio.Observe([.. voice, .. onset]);
        else
        {
            audio.Observe(voice);
            audio.Observe(onset);
        }
        Assert.False(audio.HasCut);
        audio.Observe(voice);
        Assert.True(audio.HasCut);
        audio.Observe(voice);
        Assert.False(audio.HasCut);
    }

    [Theory]
    [InlineData(true, "missing")]
    [InlineData(true, "null")]
    [InlineData(true, "number")]
    [InlineData(false, "missing")]
    [InlineData(false, "null")]
    [InlineData(false, "number")]
    public void Only_explicit_empty_finals_can_bridge_a_speech_gap(bool source, string malformed)
    {
        var captions = new LiveCaptionAssembler();
        void Accept(object frame) => Assert.Empty(captions.Apply(JsonSerializer.SerializeToElement(frame)));
        Accept(new { type = "input_audio_buffer.speech_started", item_id = "s", audio_start_ms = 6000 });
        Accept(new { type = "input_audio_buffer.speech_stopped", item_id = "s", audio_end_ms = 7000 });
        Accept(new { type = "conversation.item.created", previous_item_id = "s", item = new { id = "t", role = "assistant" } });
        const string completed = "conversation.item.input_audio_transcription.completed";
        if (source) Accept(new { type = "response.text.done", item_id = "t", text = "" });
        else Accept(new { type = completed, item_id = "s", transcript = "" });
        var receipt = new Dictionary<string, object?>
        {
            ["type"] = source ? completed : "response.text.done",
            ["item_id"] = source ? "s" : "t"
        };
        var field = source ? "transcript" : "text";
        if (malformed != "missing") receipt[field] = malformed == "null" ? null : 0;
        Accept(receipt);
        Assert.Null(captions.EmptyTurnEndMs);

        // 缺失值不能提前关闭配对，后续有效终稿仍须接收。
        receipt[field] = "";
        Accept(receipt);
        Assert.Equal(7000, captions.EmptyTurnEndMs);
    }

    [Fact]
    public void A_low_voice_with_harmonics_does_not_activate_the_music_filter()
    {
        var speech = new byte[32000];
        AddTone(speech, 140, 5000);
        AddTone(speech, 280, 5000);
        AddTone(speech, 420, 3500);
        AddTone(speech, 560, 2000);
        AddTone(speech, 1120, 1200);
        var copy = speech.ToArray();
        var focus = new LiveSpeechFocus();
        for (var i = 0; i < 5; i++)
        {
            focus.Process(copy, 1);
            focus.CaptionArrived();
        }
        Assert.Equal(speech, copy);
    }

    private static void AddTone(byte[] pcm, int hz, int level)
    {
        for (var i = 0; i < pcm.Length / 2; i++)
        {
            var current = BinaryPrimitives.ReadInt16LittleEndian(pcm.AsSpan(2 * i));
            var wave = level * Math.Sin(2 * Math.PI * i * hz / 16000);
            BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(2 * i), checked((short)(current + wave)));
        }
    }

    [Theory]
    [InlineData(7000, 7448, 640, 640, true)]
    [InlineData(7000, 7500, 1480, 1110, true)]
    [InlineData(7000, 7501, 640, 640, false)]
    [InlineData(7000, 6999, 640, 640, false)]
    [InlineData(7000, 7448, 1510, 1510, false)]
    [InlineData(7000, 7448, 640, 470, false)]
    [InlineData(7000, 7448, 640, 0, false)]
    [InlineData(4500, 4600, 640, 640, false)]
    [InlineData(7700, 7800, 640, 640, false)]
    [InlineData(null, 7448, 640, 640, false)]
    [InlineData(7000, null, 640, 640, false)]
    public void Recovery_bridges_only_fresh_adjacent_empty_turns_with_real_signal(
        int? end, int? start, int gap, int signal, bool bridge)
    {
        var policy = new LiveSwitchPolicy();
        var audio = new LiveAudioBreak();
        var voice = Tone(0, 6000);
        policy.SpeechStarted(audio);
        for (var i = 0; i < 7; i++)
        {
            audio.Observe(voice);
            Assert.False(policy.ShouldSwitch(audio, true));
        }
        var pcm = voice.Concat(voice).ToArray();
        audio.Observe(new byte[(gap - signal) * 32]);
        audio.Observe(pcm.AsSpan(0, signal * 32));
        Assert.False(policy.ShouldSwitch(audio, false));
        policy.SpeechStarted(audio, end, start);
        audio.Observe(voice);
        Assert.Equal(bridge, policy.ShouldSwitch(audio, true));
    }

    [Theory]
    [InlineData("one two", "one, two.", false)]
    [InlineData("one two", "one too", true)]
    [InlineData("你好", "你好！", false)]
    [InlineData("第 1", "第 12", true)]
    [InlineData("a", "a𠀀", true)]
    public void Content_updates_are_distinct_from_formatting_and_delivery(
        string partial, string final, bool advances)
    {
        var captions = new LiveCaptionAssembler();
        LiveCaption Accept(object frame) => Assert.Single(captions.Apply(JsonSerializer.SerializeToElement(frame)));
        var first = Accept(new
        {
            type = "conversation.item.input_audio_transcription.delta", item_id = "s", delta = partial
        });
        Assert.True(first.HasTextProgress);
        var update = Accept(new
        {
            type = "conversation.item.input_audio_transcription.completed", item_id = "s", transcript = final
        });
        Assert.Equal(advances, update.HasTextProgress);
        Assert.Equal(final, update.Text);
        var bind = new { type = "conversation.item.created", previous_item_id = "s", item = new { id = "t", role = "assistant" } };
        Assert.Empty(captions.Apply(JsonSerializer.SerializeToElement(bind)));
        Assert.True(Accept(new { type = "response.text.delta", item_id = "t", delta = "译文" }).HasTextProgress);
        var done = Accept(new { type = "response.text.done", item_id = "t", text = "译文" });
        Assert.True(done.Final);
        Assert.False(done.HasTextProgress);
    }

    [Fact]
    public async Task Adjacent_empty_turns_keep_the_stall_clock_when_audio_never_stoppedAsync()
    {
        using var factory = new LiveFactory(maxSeconds: 30);
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Free);
        using var socket = await OpenSwitchAsync(factory, http, 20);
        using var old = factory.UpstreamSocket;
        using var next = AttachNext(factory);
        var voice = Tone(0, 6000);
        await ForwardAsync(socket, old, voice);
        await old.SendTextAsync("""{"type":"input_audio_buffer.speech_started","item_id":"tail","audio_start_ms":80}""");
        await SyncSpeechEventsAsync(socket, old, 1);
        for (var i = 0; i < 6; i++) await ForwardAsync(socket, old, voice);
        // 复现停声后 640 ms 才收到下一次开口，模型给出的两句间隔实际为 448 ms。
        await EmptyTurnAsync(old, 7000);
        await SyncSpeechEventsAsync(socket, old, 7);
        await ForwardAsync(socket, old, voice[..(640 * 32)]);
        await BeginNextAsync(old, 7448);
        await SyncSpeechEventsAsync(socket, old, 8);
        await ForwardAsync(socket, old, voice);
        await ForwardAsync(socket, old, voice[..(320 * 32)]);
        Assert.Equal(1, factory.Connections);
        await socket.SendBinaryAsync(voice[..1280]);
        await ReceiveAsync(next, "session.update").WaitAsync(TimeSpan.FromSeconds(3));
        await next.SendTextAsync(Updated);
        await ReceiveAsync(old, "session.finish");
        await old.SendTextAsync(FinishedStream);
        await ReceiveAsync(socket, "speechResumed");
        Assert.Equal(voice[..1280], (await ReceiveAsync(next, "input_audio_buffer.append")).GetProperty("audio").GetBytesFromBase64());
        await FinishLiveAsync(socket, next, 0);
        Assert.Equal(2, factory.Connections);
        Assert.Equal(160, await BilledCharsAsync(http));
    }

    private static async Task SyncSpeechEventsAsync(WebSocket client, WebSocket upstream, int seconds)
    {
        var usage = new { input_tokens_details = new { audio_tokens = seconds * 7 } };
        await upstream.SendTextAsync(JsonSerializer.Serialize(new { type = "response.done", response = new { usage } }));
        Assert.Equal(seconds, (await ReceiveAsync(client, "usage")).Number("seconds"));
    }

    [Theory]
    [InlineData(10, true)]
    [InlineData(20, true)]
    [InlineData(30, false)]
    public void A_short_soft_onset_keeps_a_confirmed_cut_and_its_transport(int riseMs, bool expected)
    {
        var audio = new LiveAudioBreak();
        var policy = new LiveSwitchPolicy();
        var voice = Tone(0, 6000);
        for (var i = 0; i < 8; i++) audio.Observe(voice);
        policy.Progress(audio);
        audio.Observe(new byte[120 * 32]);
        Assert.True(policy.ShouldPrepare(audio, false, false));
        audio.Observe([.. new byte[(40 - riseMs) * 32], .. SoftRise(riseMs)]);
        Assert.False(policy.ShouldSwitch(audio, false));
        Assert.Equal(expected, policy.ShouldPrepare(audio, false, true));
        audio.Observe(voice.AsSpan(0, 1280));
        Assert.Equal(expected, policy.ShouldSwitch(audio, false));
        Assert.True(audio.Matches(8000, 8160 - riseMs));
        audio.Observe(voice.AsSpan(0, 1280));
        Assert.False(audio.HasCut);
    }

    [Theory]
    [InlineData(70, 10, false)]
    [InlineData(80, 10, true)]
    [InlineData(1980, 20, true)]
    [InlineData(1990, 20, false)]
    public void A_soft_onset_cannot_extend_the_gap_limits(int silenceMs, int riseMs, bool cut)
    {
        var audio = new LiveAudioBreak();
        var voice = Tone(0, 6000)[..1280];
        audio.Observe(voice);
        audio.Observe(new byte[silenceMs * 32]);
        audio.Observe([.. SoftRise(riseMs), .. voice]);
        Assert.Equal(cut, audio.HasCut);
    }

    [Fact]
    public void Weak_noise_or_mixed_packets_do_not_invent_a_cut()
    {
        var audio = new LiveAudioBreak();
        var voice = Tone(0, 6000)[..1280];
        audio.Observe([.. voice, .. new byte[3200], .. SoftRise(10), .. voice]);
        Assert.False(audio.HasCut);
        audio.Observe(new byte[3200]);
        audio.Observe([.. SoftRise(10), .. new byte[320], .. voice]);
        Assert.False(audio.HasCut);
        audio.Observe([.. SoftRise(60), .. new byte[3200]]);
        audio.Observe([.. SoftRise(10), .. voice]);
        Assert.False(audio.HasCut);
    }

    private static byte[] SoftRise(int ms)
    {
        var samples = new byte[32 * ms];
        for (var i = 0; i < samples.Length; i += 2)
            BinaryPrimitives.WriteInt16LittleEndian(samples.AsSpan(i), 49);
        return samples;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Repeated_bass_does_not_drop_focus_during_a_short_voice_burst(bool replace)
    {
        var focus = new LiveSpeechFocus();
        focus.Process(Tone(12000, 4000)[..12800], 1);
        if (replace)
        {
            var next = new LiveSpeechFocus();
            next.ContinueAudio(focus);
            focus = next;
        }
        var speech = Tone(4500, 6000)[..6400];
        focus.Process(speech, 1);
        // 已连续压制重低音。人声短暂越过 60% 时，下一拍低音不应原样透过。
        var bass = Tone(12000, 4000)[..3200];
        focus.Process(bass, 1);
        Assert.True(Peak(bass) < 12500);
        var clean = Tone(0, 6000);
        focus.Process(clean, 1);
        Assert.Equal(Tone(0, 6000)[8000..], clean[8000..]);
    }

    private static int Peak(byte[] pcm)
    {
        var peak = 0;
        for (var i = 0; i < pcm.Length; i += 2)
            peak = Math.Max(peak, Math.Abs((int)BinaryPrimitives.ReadInt16LittleEndian(pcm.AsSpan(i))));
        return peak;
    }

    [Fact]
    public void A_single_bass_hit_does_not_change_the_following_normal_voice()
    {
        var focus = new LiveSpeechFocus();
        focus.Process(Tone(12000, 4000)[..3200], null);
        var normal = Tone(4500, 6000);
        focus.Process(normal, null);
        Assert.Equal(Tone(4500, 6000)[4000..], normal[4000..]);
    }

    [Fact]
    public async Task Punctuation_after_real_text_does_not_hide_a_stallAsync()
    {
        var factory = await FreshFactoryAsync();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Free);
        using var upstream = factory.UpstreamSocket;
        using var socket = await ReadyAsync(factory, http);
        await upstream.SendTextAsync("""{"type":"input_audio_buffer.speech_started","item_id":"current"}""");
        await upstream.SendTextAsync("""{"type":"conversation.item.input_audio_transcription.delta","item_id":"current","delta":"Hello"}""");
        await CaptionAsync(socket, 1, "Hello", "", false);
        var mixed = Tone(4500, 6000);
        for (var i = 0; i < 3; i++) await ForwardAsync(socket, upstream, mixed);
        await upstream.SendTextAsync("""{"type":"conversation.item.input_audio_transcription.delta","item_id":"current","delta":", "}""");
        await CaptionAsync(socket, 1, "Hello, ", "", false);
        await ForwardAsync(socket, upstream, mixed);
        Assert.True(Amplitude(await ForwardAsync(socket, upstream, mixed), 80) < 1600);
        await FinishLiveAsync(socket, upstream, 5);
    }
}
