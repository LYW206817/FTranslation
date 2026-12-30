using System.Net.WebSockets;
using System.Text.Json;
using FastTranslation.Server.Domain;
using FastTranslation.Server.Gateway;
using Xunit;

namespace FastTranslation.Server.Tests;

public sealed partial class LiveTranslationSwitchTests
{
    [Fact]
    public async Task An_opted_in_client_gets_one_resume_before_text_without_creating_billable_captions()
    {
        var factory = await FreshFactoryAsync();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Free);
        using var upstream = factory.UpstreamSocket;
        using var socket = await ConnectAsync(factory, http);
        await socket.SendTextAsync("""{"type":"start","sampleRate":16000,"notifyResume":true}""");
        await ReceiveAsync(upstream, "session.update");
        await upstream.SendTextAsync(Updated);
        await ReceiveAsync(socket, "ready");
        await SendBreakAsync(socket, upstream, 150);
        await EmptyTurnAsync(upstream);
        await BeginNextAsync(upstream, 1120);
        await BeginNextAsync(upstream, 1120);
        await upstream.SendTextAsync("""{"type":"input_audio_buffer.speech_started","item_id":"later","audio_start_ms":1200}""");
        await socket.SendTextAsync("""{"type":"stop"}""");
        await ReceiveAsync(upstream, "session.finish");
        await upstream.SendTextAsync("""{"type":"session.finished"}""");
        var resume = await ReceiveAsync(socket, "speechResumed");
        Assert.Equal(2, resume.Number("id"));
        Assert.Equal(2, resume.EnumerateObject().Count());
        // 没有字幕也没有上游用量时，下一帧必须直接结束，不应凭开口通知生成 usage。
        await ReceiveAsync(socket, "finished");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_new_unit_supplied_only_by_finals_after_a_gap_is_still_readable(bool sourceFirst)
    {
        var captions = StartSeparatedPair("Bright ", "明亮");
        var source = new { type = "conversation.item.input_audio_transcription.completed", item_id = "two", transcript = "Bright A new day." };
        var target = new { type = "response.text.done", item_id = "r", text = "明亮新的一天。" };
        LiveCaption Accept(object frame) => captions.Apply(JsonSerializer.SerializeToElement(frame)).Single();
        Assert.False(Accept(sourceFirst ? source : target).Final);
        var last = Accept(sourceFirst ? target : source);
        Assert.True(last.Final);
        Assert.Equal("Bright \nA new day.", last.Text);
        Assert.Equal("明亮\n新的一天。", last.Target);
        Assert.Equal("A new day.", last.Text[last.SourceStart..]);
        Assert.Equal("新的一天。", last.Target[last.TargetStart..]);
    }

    [Theory]
    [InlineData(80, 1000, 1000, true)]
    [InlineData(150, 1000, 1120, true)]
    [InlineData(370, 1040, 1320, true)]
    [InlineData(20, 1000, 1020, false)]
    [InlineData(150, 500, 1120, false)]
    [InlineData(150, 1000, 1900, false)]
    [InlineData(150, 1000, 920, false)]
    public async Task Only_a_matching_audio_break_and_empty_turn_signal_a_possible_tail(
        int silence, int stop, int start, bool expected)
    {
        var factory = await FreshFactoryAsync();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Free);
        using var upstream = factory.UpstreamSocket;
        using var socket = await ReadyAsync(factory, http);
        await SendBreakAsync(socket, upstream, silence);
        await EmptyTurnAsync(upstream, stop);
        await BeginNextAsync(upstream, start);
        await CheckBreakAsync(socket, upstream, 2, expected);
        await FinishLiveAsync(socket, upstream, 5);
    }

    [Theory]
    [InlineData(280, "", "", true)]
    [InlineData(280, "Several guests are carrying ", "几位客人拿着 ", true)]
    [InlineData(280, "Hello!", "你好！", false)]
    [InlineData(280, "Several guests are here.", "几位客人来了。", false)]
    [InlineData(1300, "", "", false)]
    public async Task Only_a_brief_empty_or_unfinished_turn_can_pass_the_break_to_the_next_voice(
        int duration, string source, string target, bool expected)
    {
        var factory = await FreshFactoryAsync();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Free);
        using var upstream = factory.UpstreamSocket;
        using var socket = await ReadyAsync(factory, http);
        await SendBreakAsync(socket, upstream, 150);
        await EmptyTurnAsync(upstream);
        await upstream.SendTextAsync("""{"type":"input_audio_buffer.speech_started","item_id":"brief","audio_start_ms":1120}""");
        await upstream.SendTextAsync(JsonSerializer.Serialize(new
        {
            type = "input_audio_buffer.speech_stopped", item_id = "brief", audio_end_ms = 1120 + duration
        }));
        await upstream.SendTextAsync(JsonSerializer.Serialize(new
        {
            type = "conversation.item.input_audio_transcription.completed", item_id = "brief", transcript = source
        }));
        if (source.Length > 0) await CaptionAsync(socket, 2, source, "", false);
        await upstream.SendTextAsync("""{"type":"conversation.item.created","item":{"role":"assistant","id":"skip"},"previous_item_id":"brief"}""");
        await upstream.SendTextAsync(JsonSerializer.Serialize(new { type = "response.text.done", item_id = "skip", text = target }));
        if (target.Length > 0) await CaptionAsync(socket, 2, source, target, true);
        await BeginNextAsync(upstream, 1120 + duration);
        await CheckBreakAsync(socket, upstream, 3, expected);
        await FinishLiveAsync(socket, upstream, 5);
    }

    [Theory]
    [InlineData("I", "I'm ready.", true)]
    [InlineData("I", "I’m ready.", false)]
    [InlineData("re", "re-open", true)]
    [InlineData("It'", "It's mine.", false)]
    [InlineData("re-", "re-open", false)]
    [InlineData("1", "1.5 litres", true)]
    public void A_word_connector_or_decimal_in_a_final_does_not_split_the_word(string part, string whole, bool first)
    {
        var captions = StartSeparatedPair(part, "我");
        var source = new { type = "conversation.item.input_audio_transcription.completed", item_id = "two", transcript = whole };
        var target = new { type = "response.text.done", item_id = "r", text = "我准备好了。" };
        _ = captions.Apply(JsonSerializer.SerializeToElement(first ? (object)source : target)).ToArray();
        var final = captions.Apply(JsonSerializer.SerializeToElement(first ? (object)target : source)).Single();
        Assert.Equal(whole, final.Text);
        Assert.Equal("我准备好了。", final.Target);
        Assert.Equal(0, final.SourceStart);
    }

    [Theory]
    [InlineData("Starting", "开始了")]
    [InlineData("Start!", "开始！")]
    [InlineData("Stop", "停")]
    public void Finishing_a_word_or_correcting_it_cannot_create_a_second_unit(string original, string translation)
    {
        var captions = StartSeparatedPair("Start", "开始");
        var source = new { type = "conversation.item.input_audio_transcription.completed", item_id = "two", transcript = original };
        var target = new { type = "response.text.done", item_id = "r", text = translation };
        _ = captions.Apply(JsonSerializer.SerializeToElement(source)).ToList();
        var final = captions.Apply(JsonSerializer.SerializeToElement(target)).Single();
        Assert.Equal(original, final.Text);
        Assert.Equal(translation, final.Target);
        Assert.Equal(0, final.SourceStart);
        Assert.Equal(0, final.TargetStart);
    }

    private static async Task SendBreakAsync(WebSocket socket, WebSocket upstream, int silence)
    {
        var speech = Tone(0, 6000);
        // 接收包不必落在 10ms 窗口上。检测不应改样本、补静音或攒包。
        byte[] pcm = [.. speech, .. new byte[32 * silence], .. speech[..3200]];
        foreach (var part in pcm.Chunk(3126))
            Assert.Equal(part, await ForwardAsync(socket, upstream, part));
    }

    private static async Task CheckBreakAsync(WebSocket socket, WebSocket upstream, int id, bool expected)
    {
        await upstream.SendTextAsync("""{"type":"conversation.item.input_audio_transcription.delta","item_id":"next","delta":"Before "}""");
        var first = await CaptionAsync(socket, id, "Before ", "", false);
        Assert.Equal(expected, first.Field("afterGap").ValueKind == JsonValueKind.True);
        await upstream.SendTextAsync("""{"type":"response.text.delta","item_id":"reply","delta":"之前"}""");
        await CaptionAsync(socket, id, "Before ", "之前", false);
        await upstream.SendTextAsync("""{"type":"response.inference_unit_finished","item_id":"reply"}""");
        await upstream.SendTextAsync("""{"type":"conversation.item.input_audio_transcription.delta","item_id":"next","delta":"Ready?"}""");
        var source = expected ? "Before \nReady?" : "Before Ready?";
        AssertCue(await CaptionAsync(socket, id, source, "之前", false), "Ready?", "");
        await upstream.SendTextAsync("""{"type":"response.text.delta","item_id":"reply","delta":"准备好了吗？"}""");
        var target = expected ? "之前\n准备好了吗？" : "之前准备好了吗？";
        AssertCue(await CaptionAsync(socket, id, source, target, false), "Ready?", "准备好了吗？");
    }
}
