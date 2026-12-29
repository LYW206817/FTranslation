using System.Buffers.Binary;
using System.Net.WebSockets;
using System.Text.Json;
using FastTranslation.Server.Domain;
using FastTranslation.Server.Gateway;
using Xunit;

namespace FastTranslation.Server.Tests;

public sealed partial class LiveTranslationTests
{
    [Fact]
    public async Task Music_bass_is_reduced_without_dropping_the_voice_band_or_adding_audio()
    {
        using var factory = new LiveFactory();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Free);
        using var upstream = factory.UpstreamSocket;
        using var socket = await ReadyAsync(factory, http);
        var clean = Tone(0, 6000);
        Assert.Equal(clean, await ForwardAsync(socket, upstream, clean));

        var mix = Tone(12000, 4000);
        var filtered = await ForwardAsync(socket, upstream, mix);
        Assert.True(Amplitude(filtered, 80) < 4000);
        Assert.InRange(Amplitude(filtered, 1200), 7200, 8800);
        await FinishLiveAsync(socket, upstream, 0);
    }

    [Fact]
    public async Task Stalled_speech_recovers_in_place_and_normal_sound_returns_after_caption_progress()
    {
        using var factory = new LiveFactory();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Free);
        using var upstream = factory.UpstreamSocket;
        using var socket = await ReadyAsync(factory, http);
        var mixed = Tone(4500, 6000);
        Assert.Equal(mixed, await ForwardAsync(socket, upstream, mixed));
        await upstream.SendTextAsync("""{"type":"input_audio_buffer.speech_started","item_id":"one"}""");
        await upstream.SendTextAsync("""{"type":"conversation.item.input_audio_transcription.delta","item_id":"one","delta":"Hello"}""");
        await CaptionAsync(socket, 1, "Hello", "", false);
        for (var i = 0; i < 5; i++) await ForwardAsync(socket, upstream, mixed);
        var recovered = await ForwardAsync(socket, upstream, mixed);
        Assert.True(Amplitude(recovered, 80) < 1600);
        Assert.InRange(Amplitude(recovered, 1200), 10800, 13200);

        await upstream.SendTextAsync("""{"type":"conversation.item.created","previous_item_id":"one","item":{"id":"out","role":"assistant"}}""");
        await upstream.SendTextAsync("""{"type":"response.text.delta","item_id":"out","delta":"你好"}""");
        await CaptionAsync(socket, 1, "Hello", "你好", false);
        await ForwardAsync(socket, upstream, mixed);
        await ForwardAsync(socket, upstream, mixed);
        Assert.Equal(mixed, await ForwardAsync(socket, upstream, mixed));
        await FinishLiveAsync(socket, upstream, 10);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Late_text_and_replayed_turns_do_not_interfere_with_a_silent_first_caption(bool replay)
    {
        using var factory = new LiveFactory();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Free);
        using var upstream = factory.UpstreamSocket;
        using var socket = await ReadyAsync(factory, http);
        const string startA = """{"type":"input_audio_buffer.speech_started","item_id":"a","event_id":"start-a"}""";
        await upstream.SendTextAsync(startA);
        await upstream.SendTextAsync("""{"type":"conversation.item.input_audio_transcription.delta","item_id":"a","delta":"Hello"}""");
        await CaptionAsync(socket, 1, "Hello", "", false);
        await upstream.SendTextAsync("""{"type":"input_audio_buffer.speech_started","item_id":"b","event_id":"start-b"}""");
        await upstream.SendTextAsync("""{"type":"conversation.item.created","previous_item_id":"a","item":{"role":"assistant","id":"out"}}""");
        await upstream.SendTextAsync("""{"type":"response.text.delta","item_id":"out","delta":"你"}""");
        await CaptionAsync(socket, 1, "Hello", "你", false);
        var mixed = Tone(4500, 6000);
        for (var i = 0; i < 3; i++) Assert.Equal(mixed, await ForwardAsync(socket, upstream, mixed));
        if (replay) await upstream.SendTextAsync(startA);
        await upstream.SendTextAsync("""{"type":"input_audio_buffer.speech_stopped","item_id":"a"}""");
        await upstream.SendTextAsync("""{"type":"response.text.delta","item_id":"out","delta":"好"}""");
        await CaptionAsync(socket, 1, "Hello", "你好", false);
        await ForwardAsync(socket, upstream, mixed);
        Assert.True(Amplitude(await ForwardAsync(socket, upstream, mixed), 80) < 1600);
        await upstream.SendTextAsync("""{"type":"input_audio_buffer.speech_stopped","item_id":"b"}""");
        for (var i = 0; i < 5; i++) await ForwardAsync(socket, upstream, mixed);
        Assert.Equal(mixed, await ForwardAsync(socket, upstream, mixed));
        await FinishLiveAsync(socket, upstream, 11);
    }

    [Fact]
    public void Replayed_start_without_event_id_cannot_reactivate_a_stopped_turn()
    {
        var captions = new LiveCaptionAssembler();
        var start = JsonSerializer.SerializeToElement(new { type = "input_audio_buffer.speech_started", item_id = "a" });
        var stop = JsonSerializer.SerializeToElement(new { type = "input_audio_buffer.speech_stopped", item_id = "a" });
        Assert.Empty(captions.Apply(start));
        Assert.Equal(1, captions.ActiveSpeechNumber);
        Assert.Empty(captions.Apply(stop));
        Assert.Empty(captions.Apply(start));
        Assert.Null(captions.ActiveSpeechNumber);
    }

    [Fact]
    public void Processing_is_packet_independent_and_quiet_pauses_do_not_count_as_stalled_speech()
    {
        var signal = Tone(12000, 4000);
        var packets = signal.ToArray();
        var focus = new LiveSpeechFocus();
        focus.Process(signal, null);
        var split = new LiveSpeechFocus();
        for (var i = 0; i < packets.Length; i += 1280) split.Process(packets.AsSpan(i, 1280), null);
        Assert.Equal(signal, packets);

        var quiet = new byte[32000];
        for (var i = 0; i < 6; i++) focus.Process(quiet, 1);
        Assert.All(quiet, value => Assert.Equal(0, value));
        var moderate = Tone(4500, 6000);
        focus.Process(moderate, 1);
        Assert.Equal(Tone(4500, 6000), moderate);
    }

    [Fact]
    public void A_new_turn_or_subtitle_resets_the_stall_window_and_loud_peaks_do_not_wrap()
    {
        var focus = new LiveSpeechFocus();
        var moderate = Tone(4500, 6000);
        for (var i = 0; i < 3; i++) focus.Process(moderate, 1);
        for (var i = 0; i < 3; i++) focus.Process(moderate, 2);
        focus.CaptionArrived();
        for (var i = 0; i < 3; i++) focus.Process(moderate, 2);
        Assert.Equal(Tone(4500, 6000), moderate);
        focus.Process(Tone(20000, 2000), null);
        var clean = Tone(0, 31000);
        focus.Process(clean, null);
        Assert.True(BinaryPrimitives.ReadInt16LittleEndian(clean.AsSpan(6)) > 24000);
        Assert.True(BinaryPrimitives.ReadInt16LittleEndian(clean.AsSpan(20)) < -24000);
        Assert.Equal(Tone(0, 31000)[8000..], clean[8000..]);
    }

    private static async Task<byte[]> ForwardAsync(WebSocket socket, WebSocket upstream, byte[] pcm)
    {
        await socket.SendBinaryAsync(pcm);
        var frame = await ReceiveAsync(upstream, "input_audio_buffer.append");
        var sent = frame.GetProperty("audio").GetBytesFromBase64();
        Assert.Equal(pcm.Length, sent.Length);
        return sent;
    }

    private static async Task FinishLiveAsync(WebSocket socket, WebSocket upstream, int seconds)
    {
        await socket.SendTextAsync("""{"type":"stop"}""");
        await ReceiveAsync(upstream, "session.finish");
        await upstream.SendTextAsync("""{"type":"session.finished"}""");
        if (seconds > 0)
            Assert.Equal(seconds, (await ReceiveAsync(socket, "usage")).GetProperty("seconds").GetInt32());
        await ReceiveAsync(socket, "finished");
    }

    private static byte[] Tone(int bass, int voice)
    {
        var pcm = new byte[32000];
        for (var i = 0; i < 16000; i++)
        {
            var phase = 2 * Math.PI * i / 16000;
            var sample = bass * Math.Sin(phase * 80) + voice * Math.Sin(phase * 1200);
            BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(i * 2), (short)sample);
        }
        return pcm;
    }

    private static double Amplitude(byte[] pcm, int hz)
    {
        double real = 0, imaginary = 0;
        for (var i = 8000; i < 16000; i++)
        {
            var phase = 2 * Math.PI * i * hz / 16000;
            var sample = BinaryPrimitives.ReadInt16LittleEndian(pcm.AsSpan(i * 2));
            real += sample * Math.Cos(phase);
            imaginary += sample * Math.Sin(phase);
        }
        return Math.Sqrt(real * real + imaginary * imaginary) / 4000;
    }
}
