using System.Net.WebSockets;
using System.Text.Json;
using FastTranslation.Server.Domain;
using FastTranslation.Server.Gateway;
using Xunit;

namespace FastTranslation.Server.Tests;

public sealed partial class LiveTranslationPhraseTests
{
    [Theory]
    [InlineData(80, 230, " you", true)]
    [InlineData(80, 230, " We", true)]
    [InlineData(80, 230, " young", false)]
    [InlineData(80, 230, " you can", false)]
    [InlineData(80, 230, "d in", true)]
    [InlineData(80, 230, "d in this city", false)]
    [InlineData(80, 230, "light in", false)]
    [InlineData(80, 230, "s in", false)]
    [InlineData(80, 450, "d in", false)]
    [InlineData(0, 230, "d in", false)]
    [InlineData(80, 450, " you", false)]
    [InlineData(0, 230, " you", false)]
    public async Task Standard_handoff_holds_only_the_unconfirmed_word_at_a_timed_pauseAsync(
        int silence, int wordStart, string suffix, bool hold)
    {
        var factory = await FreshFactoryAsync();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Light);
        using var model = factory.StandardSocket;
        using var socket = await OpenStandardAsync(factory, http, model);
        var pcm = Enumerable.Repeat((byte)24, 32000).ToArray();
        Array.Clear(pcm, 240 * 32, silence * 32);
        await socket.SendBinaryAsync(pcm);
        await model.ReceiveAsync(new ArraySegment<byte>(new byte[32000]), CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(5));
        await ConfirmAudioProgressAsync(socket, model);
        const string opening = "Do readers come back every day";
        await DraftAsync(socket, model, opening);
        var words = new[]
        {
            new { text = "Do readers come back every", begin_time = 0, end_time = 210 },
            new { text = " day", begin_time = wordStart, end_time = wordStart + 150 },
            new { text = suffix, begin_time = 640, end_time = 850 }
        };
        var text = opening + suffix;
        await model.SendTextAsync(JsonSerializer.Serialize(new
        {
            header = new { @event = "result-generated" },
            payload = new { output = new { sentence = new { sentence_id = 1, text, words } } }
        }));
        await CaptionAsync(socket, 1, hold ? opening : text, "", false);
        Assert.Empty(factory.Upstream.Calls);
        const string full = opening + "? Do you know why?";
        await model.SendTextAsync(RecognitionFrame(full, true));
        await CaptionAsync(socket, 1, full, "", false);
        await CaptionAsync(socket, 1, full, "translated", true);
        await FinishPreviewSessionAsync(socket, model);
        Assert.Equal(full, ReadPhrase(Assert.Single(factory.Upstream.Calls).Body));
    }

    [Theory]
    [InlineData("How often do they travel", " you", " you mentioned before")]
    [InlineData("How often do they travel", " I", "? I have an idea")]
    [InlineData("We went running", "d to", ". Do you exercise?")]
    public void Standard_handoff_releases_the_next_snapshot_without_losing_the_source(
        string prefix, string uncertain, string correction)
    {
        var line = new StandardSpeechSentence(1, "zh");
        line.Update(prefix, false, 0);
        line.Update(prefix + uncertain, false, prefix.Length);
        Assert.Equal(prefix, line.DraftText);
        Assert.Equal(prefix + uncertain, line.Text);
        line.Update(prefix + correction, false, prefix.Length);
        Assert.Equal(prefix + correction, line.DraftText);
        line.Update(prefix + uncertain, true, 0);
        Assert.Equal(prefix + uncertain, line.DraftText);
    }

    [Fact]
    public void Standard_handoff_allows_a_single_opening_word_to_grow()
    {
        var line = new StandardSpeechSentence(1, "zh");
        line.Update("Star", false, 0);
        line.Update("Start in", false, 4);
        Assert.Equal("Start in", line.DraftText);
        line.Update("Start on", false, 4);
        Assert.Equal("Start on", line.DraftText);
    }

    [Theory]
    [InlineData("Do you usually read the paper", " without taking notes?")]
    [InlineData("The class meets here every morning", " when the sun rises.")]
    public async Task Standard_handoff_uses_the_sentence_window_for_a_new_stable_openingAsync(
        string opening, string continuation)
    {
        var factory = await FreshFactoryAsync();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Light);
        using var model = factory.StandardSocket;
        using var socket = await OpenStandardAsync(factory, http, model);
        const string first = "Is that the last stop?";
        var second = first + " " + opening;
        await DraftAsync(socket, model, first);
        await DraftAsync(socket, model, second);
        await CaptionAsync(socket, 1, second, "translated", false);
        await SendSpeechSampleAsync(socket, model, 22400);
        await ConfirmAudioProgressAsync(socket, model);
        var full = second + continuation;
        await DraftAsync(socket, model, full, "translated");
        await CaptionAsync(socket, 1, full, "translatedtranslated", false);
        Assert.Equal([first, opening], factory.Upstream.Calls.Select(call => ReadPhrase(call.Body)));
        await model.SendTextAsync(RecognitionFrame(full, true));
        await CaptionAsync(socket, 1, full, "translatedtranslated", false);
        await CaptionAsync(socket, 1, full, "translatedtranslatedtranslated", true);
        await FinishPreviewSessionAsync(socket, model);
        Assert.Equal([first, opening, continuation.Trim()], factory.Upstream.Calls.Select(call => ReadPhrase(call.Body)));
    }

    [Fact]
    public void Standard_handoff_keeps_the_revised_context_when_the_input_is_unchanged()
    {
        const string raw = " a little more experience";
        const string prefix = "Today,";
        var phrase = new StandardSpeechSentence.Phrase(raw, false);
        Assert.Equal(raw.Length, phrase.Match(prefix + raw, prefix.Length, out var aligned));
        Assert.True(aligned.FollowsComma);
        Assert.Same(raw, aligned.Raw);
        Assert.Equal(raw.Length, aligned.Match(prefix + raw + " matters", prefix.Length, out var repeated));
        Assert.Equal(aligned, repeated);
    }

    [Theory]
    [InlineData(" the or", "bit was large", " A new", " A new season arrives.", "A new season arrives.")]
    [InlineData(" the or", "bit was large", " A B", " A B test follows.", "the or A B test follows.")]
    [InlineData(" the or the", " a new", " A new", " A new season arrives.", "A new season arrives.")]
    public void Standard_handoff_stops_at_the_comma_while_the_next_opening_grows(
        string fragment, string previous, string shortOpening, string fullOpening, string expected)
    {
        const string sentence = "We stopped beside the bridge,";
        string interrupted = sentence + fragment;
        var line = new StandardSpeechSentence(1, "zh");
        line.Update(interrupted + previous, false, 0);
        int end = line.Update(interrupted + shortOpening, false, interrupted.Length);
        Assert.Equal(sentence, line.Untranslated(end).Input);
        line.Append(end, "在桥边停下，");
        string full = interrupted + fullOpening;
        line.Update(full, true, 0);
        Assert.True(line.IsAligned);
        Assert.Equal(full, line.Text);
        Assert.Equal(expected, line.Untranslated(full.Length).Input);
    }

    private const string QualifiedOpening = "We discussed our new routines and the habits";

    [Theory]
    [InlineData("Do you want to start reading in Spanish", "ithout trying", " without translating", " without translating every word?")]
    [InlineData("Do you want to start reading in Spanish", "without trying", " without translating", " without translating every word?")]
    [InlineData(QualifiedOpening, " in our", " in our twentiess", " in our twenties together.")]
    public async Task Standard_handoff_advances_stable_sentence_openings_without_sending_the_tailAsync(
        string opening, string before, string after, string finalTail)
    {
        var factory = await FreshFactoryAsync();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Light);
        using var model = factory.StandardSocket;
        using var socket = await OpenStandardAsync(factory, http, model);
        const string first = "We left early.";
        var head = first + " " + opening;
        await DraftAsync(socket, model, first);
        await DraftAsync(socket, model, head + before);
        await CaptionAsync(socket, 1, head + before, "translated", false);
        await SendSpeechSampleAsync(socket, model, 720 * 32);
        await ConfirmAudioProgressAsync(socket, model);
        await DraftAsync(socket, model, head + after, "translated");
        var early = await CaptionAsync(socket, 1, head + after, "translatedtranslated", false);
        Assert.Equal(head.Length, early.GetProperty("sourceStart").GetInt32());
        var final = head + finalTail;
        await model.SendTextAsync(RecognitionFrame(final, true));
        await CaptionAsync(socket, 1, final, "translatedtranslated", false);
        await CaptionAsync(socket, 1, final, "translatedtranslatedtranslated", true);
        await FinishPreviewSessionAsync(socket, model);
        Assert.Equal([first, opening, finalTail.Trim()], factory.Upstream.Calls.Select(call => ReadPhrase(call.Body)));
    }

    [Theory]
    [InlineData(",", " in our", " in our twenties", QualifiedOpening)]
    [InlineData(".", " in their", " in our twenties", QualifiedOpening)]
    [InlineData(".", " in ours", " in our twenties", QualifiedOpening)]
    [InlineData(".", " in our", " in our t", QualifiedOpening)]
    [InlineData(".", "ing to read", " without translating")]
    [InlineData(".", "ithoutgoing soon", " without translating")]
    [InlineData(".", "ithout trying", " without t")]
    [InlineData(",", "ithout trying", " without translating")]
    [InlineData(".", "where nearby", " where nearby", "The children searched for their lost dog every")]
    [InlineData(".", "where safe", " where safe", "We should keep the extra keys hidden some")]
    [InlineData(".", " on their", " on their jackets", "We told the young hotel guests to put")]
    [InlineData(".", " in our", " in our luggage", "We asked the friendly airport staff to check")]
    [InlineData(".", " on our", " on our volunteers", "The committee finally decided that we should count")]
    public void Standard_handoff_rejects_unconfirmed_openings(
        string punctuation, string before, string after, string opening = "Do you want to start reading in Spanish")
    {
        var first = "We left early" + punctuation;
        var head = first + " " + opening;
        var line = new StandardSpeechSentence(1, "zh");
        line.Update(head + before, false, 0);
        line.Append(first.Length, "我们很早就走了。");
        var end = line.Update(head + after, false, 0);
        Assert.False(end > first.Length && line.IsFastBoundary(end));
        Assert.Equal(head + after, line.DraftText);
    }

    [Theory]
    [InlineData("We changed trains,", " when it rains")]
    [InlineData("We changed trains.", " and walked home")]
    [InlineData("We changed trains.", " without delay", ",")]
    public void Standard_handoff_does_not_accelerate_a_weak_boundary(string first, string rest, string mark = "")
    {
        const string opening = " the station was filled with travelers";
        var line = new StandardSpeechSentence(1, "zh");
        var head = first + opening + mark;
        line.Update(head + rest, false, 0);
        line.Append(first.Length, "我们换了车。");
        Assert.False(line.IsFastBoundary(head.Length));
    }

    [Fact]
    public void Standard_handoff_uses_the_lone_subject_pause_only_for_display()
    {
        const string first = "First stop.";
        const string prefix = first + " The station is near the bridge";
        var line = new StandardSpeechSentence(1, "zh");
        line.Update(prefix, false, 0);
        line.Append(first.Length, "到站。");
        line.Update(prefix + " we", false, prefix.Length);
        Assert.Equal(prefix, line.DraftText);
        Assert.False(line.IsFastBoundary(prefix.Length));
    }

    [Theory]
    [InlineData(" and then we")]
    [InlineData(" to see you")]
    [InlineData("light before we")]
    public void Standard_handoff_ignores_a_pause_before_multiple_words_even_if_the_last_is_a_pronoun(string suffix)
    {
        const string first = "First stop.";
        const string prefix = first + " Many tourists walk across this old bridge daily";
        var pcm = Enumerable.Repeat((byte)24, 32000).ToArray();
        Array.Clear(pcm, 240 * 32, 80 * 32);
        var pause = new StandardSpeechPause();
        pause.Observe(pcm, 0);
        var sentence = JsonSerializer.SerializeToElement(new
        {
            words = new[] { new { text = prefix, begin_time = 0, end_time = 360 } }
        });
        var text = prefix + suffix;
        var offset = pause.WordEnd(text, sentence);
        var line = new StandardSpeechSentence(1, "zh");
        line.Update(prefix, false, 0);
        line.Append(first.Length, "到站。");
        var end = line.Update(text, false, offset);
        Assert.Equal(text, line.DraftText);
        if (suffix.StartsWith(' '))
        {
            Assert.Equal(prefix.Length, end);
            Assert.False(line.IsFastBoundary(end));
        }
        Assert.Equal(0, offset);
    }

    [Theory]
    [InlineData(" the or A large part of our progress and success", " and the lesson", 1360, "A large part of our progress and success")]
    [InlineData(" Our team studied the bridges across the valley", " and the road", 720, "Our team studied the bridges across the valley")]
    public async Task Standard_handoff_sends_a_confirmed_parallel_phrase_before_the_next_frameAsync(
        string opening, string continuation, int elapsedMs, string request)
    {
        var factory = await FreshFactoryAsync();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Light);
        using var model = factory.StandardSocket;
        using var socket = await OpenStandardAsync(factory, http, model);
        const string first = "We reached the station,";
        var head = first + opening;
        var initial = head + continuation;
        await DraftAsync(socket, model, first);
        await DraftAsync(socket, model, initial);
        await CaptionAsync(socket, 1, initial, "translated", false);

        // 上一轮尾译之后的 560 ms 即使已有稳定切点也不能抢发。下一帧仍早于普通短语窗口。
        await SendSpeechSampleAsync(socket, model, 560 * 32);
        await ConfirmAudioProgressAsync(socket, model);
        await DraftAsync(socket, model, initial + "s", "translated");
        await SendSpeechSampleAsync(socket, model, (elapsedMs - 560) * 32);
        await ConfirmAudioProgressAsync(socket, model);
        var current = initial + "s are clear";
        await DraftAsync(socket, model, current, "translated");
        var preview = await CaptionAsync(socket, 1, current, "translatedtranslated", false);
        Assert.Equal(head.Length, preview.GetProperty("sourceStart").GetInt32());

        var final = initial + "s ahead.";
        await model.SendTextAsync(RecognitionFrame(final, true));
        await CaptionAsync(socket, 1, final, "translatedtranslated", false);
        await CaptionAsync(socket, 1, final, "translatedtranslatedtranslated", true);
        await FinishPreviewSessionAsync(socket, model);
        Assert.Equal([first, request, final[head.Length..].Trim()],
            factory.Upstream.Calls.Select(call => ReadPhrase(call.Body)));
    }

    [Theory]
    [InlineData(",", "the or A quiet village awaits.", "A quiet village awaits.")]
    [InlineData(",", "the and The morning ferry leaves.", "The morning ferry leaves.")]
    [InlineData(",", "the or the A new visitor arrived.", "A new visitor arrived.")]
    [InlineData(".", "the or A quiet village awaits.", null)]
    [InlineData(",", "the or a quiet village awaits.", null)]
    [InlineData(",", "a or A represent different symbols.", null)]
    [InlineData(",", "a and A represent different symbols.", null)]
    [InlineData(",", "a and the A matrix are independent.", null)]
    [InlineData(",", "a and The are both ignored.", null)]
    [InlineData(",", "a and The can both be ignored.", null)]
    [InlineData(",", "an and The are both ignored.", null)]
    [InlineData(",", "the or A is another choice.", null)]
    [InlineData(",", "the OR A logical operator.", null)]
    [InlineData(",", "the or A B test.", null)]
    [InlineData(",", "the orchestra took a break.", null)]
    [InlineData(",", "the or A", null)]
    public async Task Standard_handoff_filters_only_confirmed_debris_in_the_requestAsync(
        string mark, string tail, string? expected)
    {
        var factory = await FreshFactoryAsync();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Light);
        using var model = factory.StandardSocket;
        using var socket = await OpenStandardAsync(factory, http, model);
        var first = "The journey was over" + mark;
        var full = first + " " + tail;
        await DraftAsync(socket, model, first);
        await DraftAsync(socket, model, full);
        await CaptionAsync(socket, 1, full, "translated", false);
        await model.SendTextAsync(RecognitionFrame(full, true));
        await CaptionAsync(socket, 1, full, "translated", false);
        var confirmed = await CaptionAsync(socket, 1, full, "translatedtranslated", true);
        Assert.Equal(first.Length, confirmed.GetProperty("sourceStart").GetInt32());
        await FinishPreviewSessionAsync(socket, model);
        Assert.Equal([first, expected ?? tail], factory.Upstream.Calls.Select(call => ReadPhrase(call.Body)));
    }

    [Fact]
    public async Task Standard_handoff_recovers_the_filtered_opening_with_original_offsetsAsync()
    {
        var factory = await FreshFactoryAsync();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Light);
        using var model = factory.StandardSocket;
        using var socket = await OpenStandardAsync(factory, http, model);
        const string first = "Our hike was over,", restart = "A different trail begins.";
        const string full = first + " the or " + restart;
        await DraftAsync(socket, model, first);
        await DraftAsync(socket, model, first + " the s- or");
        await CaptionAsync(socket, 1, first + " the s- or", "translated", false);
        int attempts = 0;
        factory.Upstream.Responder = (_, _) => Interlocked.Increment(ref attempts) == 1
            ? StubUpstreamHandler.Json("{}", System.Net.HttpStatusCode.BadGateway) : PhraseResponse("ok");
        await model.SendTextAsync(RecognitionFrame(full, true));
        await CaptionAsync(socket, 1, full, "translated", false);
        var repaired = await CaptionAsync(socket, 1, full, "translatedok", true);
        Assert.True(repaired.GetProperty("recovered").GetBoolean());
        Assert.Equal(first.Length, repaired.GetProperty("sourceStart").GetInt32());
        await FinishPreviewSessionAsync(socket, model);
        Assert.Equal([first, restart, restart], factory.Upstream.Calls.Select(call => ReadPhrase(call.Body)));
    }

    [Theory]
    [InlineData(",", ".", true)]
    [InlineData(".", ",", true)]
    [InlineData(",", ".", false)]
    [InlineData(".", ",", false)]
    public async Task Standard_handoff_rechecks_a_revised_comma_without_retranslating_the_prefixAsync(
        string before, string after, bool inFlight)
    {
        var factory = await FreshFactoryAsync();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Light);
        using var model = factory.StandardSocket;
        using var socket = await OpenStandardAsync(factory, http, model);
        const string first = "Our walk ends here", opening = "A different trail begins.";
        const string tail = "the or " + opening;
        var draft = first + before + " " + tail;
        var full = first + after + " " + tail;
        await DraftAsync(socket, model, first + before);
        await DraftAsync(socket, model, draft);
        await CaptionAsync(socket, 1, draft, "translated", false);
        await AdvanceAudioAsync(socket, model);
        await ConfirmAudioProgressAsync(socket, model);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (inFlight) factory.Upstream.BeforeReplyAsync = (_, ct) => release.Task.WaitAsync(ct);
        try
        {
            await DraftAsync(socket, model, draft + " Now", "translated");
            if (!inFlight) await CaptionAsync(socket, 1, draft + " Now", "translatedtranslated", false);
            await model.SendTextAsync(RecognitionFrame(full, true));
            if (inFlight) await CaptionAsync(socket, 1, full, "translated", false);
        }
        finally { release.TrySetResult(); }
        var final = await CaptionAsync(socket, 1, full, "translatedtranslated", true);
        Assert.Equal(first.Length + 1, final.GetProperty("sourceStart").GetInt32());
        await FinishPreviewSessionAsync(socket, model);
        Assert.Equal([first + before, before == "," ? opening : tail, after == "," ? opening : tail],
            factory.Upstream.Calls.Select(call => ReadPhrase(call.Body)));
    }

    [Theory]
    [InlineData(" and the road", " and the roads are open", true)]
    [InlineData(" or the road", " or the roads are open", true)]
    [InlineData(" and the road", " and a railway is open", false)]
    [InlineData(" and the", " and the roads are open", false)]
    [InlineData(" and th", " and the roads are open", false)]
    [InlineData(" and the road", " and then we arrived", false)]
    [InlineData(" and the road", " or the roads are open", false)]
    [InlineData(" and the road", " and the trees are green", false)]
    [InlineData(" and the road", " and the road", false)]
    [InlineData(" and the road", " and the road, today", false)]
    [InlineData(" and the car broke", " and the carpet fell", false)]
    [InlineData(" and the road,", " and the roadside is open", false)]
    [InlineData(" and the road is", " and the road is clear", true)]
    public void Standard_handoff_fast_phrase_requires_a_stable_continuation(
        string before, string after, bool expected)
    {
        const string first = "We finished filming,";
        const string opening = " Our team studied the bridges across the valley";
        string head = first + opening;
        var line = new StandardSpeechSentence(1, "zh");
        line.Update(head + before, false, 0);
        line.Append(first.Length, "拍摄完成，");
        var end = line.Update(head + after, false, 0);
        Assert.Equal(expected, end > first.Length && line.IsFastBoundary(end));
        if (expected) Assert.Equal(head.Length, end);
        Assert.Equal(head + after, line.DraftText);
    }

    [Theory]
    [InlineData("Our team must choose between the northern route", "and the southern", "route")]
    [InlineData("Our entire team must choose\u00A0between the northern route", "and the southern", "route")]
    [InlineData("We could book either the new hotel downtown", "or the guesthouse", "nearby")]
    [InlineData("The new plan benefits both the local team", "and the visitors", "alike")]
    [InlineData("Our team studied the bridges across the s", "and the road", "nearby")]
    public async Task Standard_handoff_preserves_a_linked_phrase_until_the_finalAsync(
        string head, string rest, string last)
    {
        var factory = await FreshFactoryAsync();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Light);
        using var model = factory.StandardSocket;
        using var socket = await OpenStandardAsync(factory, http, model);
        const string first = "We finished filming,";
        var draft = first + " " + head + " " + rest;
        await DraftAsync(socket, model, first);
        await DraftAsync(socket, model, draft);
        await CaptionAsync(socket, 1, draft, "translated", false);
        await SendSpeechSampleAsync(socket, model, 720 * 32);
        await ConfirmAudioProgressAsync(socket, model);
        var current = draft + " " + last;
        await DraftAsync(socket, model, current, "translated");
        await SendSpeechSampleAsync(socket, model, 280 * 32);
        var final = current.Replace("the s and", "the street and", StringComparison.Ordinal) + ".";
        await model.SendTextAsync(RecognitionFrame(final, true));
        await CaptionAsync(socket, 1, final, "translated", false);
        await CaptionAsync(socket, 1, final, "translatedtranslated", true);
        await FinishPreviewSessionAsync(socket, model);
        Assert.Equal([first, final[(first.Length + 1)..]], factory.Upstream.Calls.Select(c => ReadPhrase(c.Body)));
    }

    // 上行循环在写完上游套接字之后才登记时长与静音。等下一枚 PCM16 样本到达，
    // 就能确认前一包已经登记，避免测试端抢先返回识别帧，不靠墙钟休眠。
    private static Task ConfirmAudioProgressAsync(WebSocket socket, WebSocket model) =>
        SendSpeechSampleAsync(socket, model, sizeof(short));
}
