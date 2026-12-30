using System.Text.Json;
using FastTranslation.Server.Domain;
using FastTranslation.Server.Gateway;
using Xunit;

namespace FastTranslation.Server.Tests;

public sealed partial class LiveTranslationPhraseTests
{
    [Theory]
    [InlineData("Hey friends, it", "Hey friends, it's Robin", "Hey friends, it's Robin.")]
    [InlineData("Hello everyone, I", "Hello everyone, I’m Alex", "Hello everyone, I’m Alex.")]
    [InlineData("Hi there, my", "Hi there, my name is May", "Hi there, my name is May.")]
    public async Task Standard_context_sends_a_short_introduction_together_before_finalAsync(
        string first, string second, string phrase)
    {
        var factory = await FreshFactoryAsync();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Light);
        using var model = factory.StandardSocket;
        using var socket = await OpenStandardAsync(factory, http, model);
        await DraftAsync(socket, model, first);
        await DraftAsync(socket, model, second);
        var current = phrase + " Welcome aboard.";
        await DraftAsync(socket, model, current);
        await CaptionAsync(socket, 1, current, "translated", false);
        Assert.Equal(second, ReadPhrase(Assert.Single(factory.Upstream.Calls).Body));
        await model.SendTextAsync(RecognitionFrame(current, true));
        await CaptionAsync(socket, 1, current, "translated", false);
        await CaptionAsync(socket, 1, current, "translatedtranslated", true);
        await FinishPreviewSessionAsync(socket, model);
        Assert.Equal([second, "Welcome aboard."], factory.Upstream.Calls.Select(c => ReadPhrase(c.Body)));
    }

    [Theory]
    [InlineData("Many people start to explore new ideas", " in their", " twenties and beyond")]
    [InlineData("We used to visit the museum together", " all", " the time during winter")]
    [InlineData("The visitors shared a few stories", " about our", " first trip together")]
    [InlineData("They were all asking", " if that was my", " first time there")]
    [InlineData("Students gathered for a reading", " of my Italian", " cookbook after lunch")]
    [InlineData("The students paid for their trip", " with around", " a hundred dollars each")]
    [InlineData("We could spend ten thousand pesos", " or around", " a hundred dollars today")]
    [InlineData("The town sits in the gap", " between two hills", " and the river.")]
    [InlineData("The cart moves along the track", " between large blocks", " and small blocks.")]
    [InlineData("The town sits in the gap", " Between two hills", " AND the river.")]
    public async Task Standard_context_chooses_an_earlier_complete_phrase_in_the_same_frameAsync(
        string head, string pending, string suffix)
    {
        var factory = await FreshFactoryAsync();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Light);
        using var model = factory.StandardSocket;
        using var socket = await OpenStandardAsync(factory, http, model);
        string draft = head + pending + suffix;
        await DraftAsync(socket, model, head + pending);
        await DraftAsync(socket, model, draft);
        var early = await CaptionAsync(socket, 1, draft, "translated", false);
        Assert.Equal(head, ReadPhrase(Assert.Single(factory.Upstream.Calls).Body));
        Assert.Equal(head.Length, early.GetProperty("sourceStart").GetInt32());
        await model.SendTextAsync(RecognitionFrame(draft, true));
        await CaptionAsync(socket, 1, draft, "translated", false);
        await CaptionAsync(socket, 1, draft, "translatedtranslated", true);
        await FinishPreviewSessionAsync(socket, model);
        Assert.Equal([head, (pending + suffix).Trim()], factory.Upstream.Calls.Select(c => ReadPhrase(c.Body)));
    }

    [Theory]
    [InlineData("The price differences across many stores", " come from the gap", " urban planning", " rural planning")]
    [InlineData("The price differences across many stores", " come from the gap", " urban planning", " rural housing policy")]
    [InlineData("The price differences across many stores", " will come from the gap", " urban planning", " rural planning")]
    [InlineData("The main difference in this new study", " is", " urban planning", " rural planning")]
    [InlineData("The delays on this route", " may come from a mismatch", " the budget", " the schedule")]
    [InlineData("Our daily travel costs may come from a mismatch", "", " the budget", " the schedule")]
    [InlineData("Our delays across several local departments", " stem from a mismatch", " the budget", " the schedule")]
    [InlineData("Our delays across several local departments", " STEM FROM A MISMATCH", " the budget", " the schedule")]
    [InlineData("The trail runs along the old ridge", "", " two valleys", " two villages")]
    public async Task Standard_context_sends_the_head_on_the_joined_frame_and_the_repaired_range_onceAsync(
        string head, string relation, string first, string second)
    {
        var factory = await FreshFactoryAsync();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Light);
        using var model = factory.StandardSocket;
        using var socket = await OpenStandardAsync(factory, http, model);
        string left = head + relation + " between" + first;
        string joined = left + second.TrimStart();
        string repaired = left + " and" + second + ".";
        await DraftAsync(socket, model, left);
        await DraftAsync(socket, model, joined);
        var shown = await CaptionAsync(socket, 1, joined, "translated", false);
        Assert.Equal(head, ReadPhrase(Assert.Single(factory.Upstream.Calls).Body));
        Assert.Equal(head.Length, shown.GetProperty("sourceStart").GetInt32());

        await model.SendTextAsync(RecognitionFrame(repaired, true));
        await CaptionAsync(socket, 1, repaired, "translated", false);
        await CaptionAsync(socket, 1, repaired, "translatedtranslated", true);
        await FinishPreviewSessionAsync(socket, model);
        Assert.Equal([head, repaired[(head.Length + 1)..]], factory.Upstream.Calls.Select(c => ReadPhrase(c.Body)));
    }

    [Theory]
    [InlineData("We walked between the lake and the hills", " and stayed overnight")]
    [InlineData("We must choose between the old main station", " and the airport")]
    [InlineData("The trail runs along the lake between two bridges", " near the beach")]
    [InlineData("The trail runs along the lake between two bridges", " and-only markers today")]
    [InlineData("The team moved the chairs between rows and desks", " and left early")]
    [InlineData("The team moved the chairs between rows And desks", " and left early")]
    [InlineData("We walked along the path between the station and the hotel", " in our city")]
    [InlineData("The class will visit both the museum and the library", " in our city")]
    [InlineData("We left a little more space between rows", " and then went home.")]
    [InlineData("These local meetings were few and far between", " during the winter")]
    [InlineData("These local meetings were few and\u00A0far between", " during the winter")]
    [InlineData("We reserved a little extra time in between", " just in case")]
    public void Standard_context_does_not_move_a_finished_or_ambiguous_range(string first, string next) =>
        Assert.Equal(first.Length, StandardSpeechBreaks.Find(first, first + next, 0));

    [Fact]
    public void Standard_context_keeps_a_coordinated_subject_with_its_modifier_when_the_last_word_changes()
    {
        const string head = "A large part of our costs and delays";
        const string subjects = head + " and the losses in our cities";
        var text = subjects + " come from";
        var cut = StandardSpeechBreaks.Find(subjects + "s", text, 0, 0, out var original);
        Assert.Equal(head, text[..cut]);
        Assert.Equal(head + " and the losses", text[..original]);
    }

    [Theory]
    [InlineData(" urban", " urban planning")]
    [InlineData(" urban planning", " urban planning and rural planning")]
    public void Standard_context_retains_the_relation_as_both_sides_stabilize(string previous, string current)
    {
        const string head = " and the losses in our cities";
        const string lead = head + " come from the gap between";
        var text = lead + current;
        var cut = StandardSpeechBreaks.Find(lead + previous, text, 0);
        Assert.Equal(head, text[..cut]);
    }

    [Fact]
    public void Standard_context_completes_both_range_items_on_a_new_period_after_an_early_subject()
    {
        const string prefix = "The delays we saw last year";
        const string rest = " come from the gap between urban planning and rural planning";
        const string text = prefix + rest + ". Because we started";
        int cut = StandardSpeechBreaks.Find(rest, text, prefix.Length, 0, out var original);
        Assert.Equal(rest, text[prefix.Length..cut]);
        Assert.Equal(" planning", text[original..cut]);
    }

    [Theory]
    [InlineData(" come from the gap between urban planning and rural planning", ". Because")]
    [InlineData(" come from the gap between urban planning and rural planning", ". because we started")]
    [InlineData(" come from the gap between urban planning and rural Capt", ". Because we started")]
    [InlineData(" come from the gap across urban planning and rural planning", ". Because we started")]
    public void Standard_context_requires_a_pair_and_a_clear_ending_to_complete_a_remaining_range(string rest, string next)
    {
        const string prefix = "The delays we saw last year";
        Assert.True(StandardSpeechBreaks.Find(rest, prefix + rest + next, prefix.Length) < prefix.Length + rest.Length);
    }

    [Fact]
    public void Standard_context_keeps_the_repaired_contrast_with_its_verb_after_a_prior_translation()
    {
        const string sent = "The schedule has changed";
        const string head = " and the delays in several cities";
        const string start = " come from the gap between";
        const string first = start + " urban planning";
        const string joined = first + "rural planning";
        const string repaired = first + " and rural planning.";
        var text = sent + head + joined;
        var cut = StandardSpeechBreaks.Find(head + first, text, sent.Length, 0, out var original);
        Assert.Equal(sent + head + start, text[..original]);
        Assert.Equal(sent + head, text[..cut]);

        var next = text[..cut] + repaired + " Because we started";
        Assert.Equal(cut, StandardSpeechBreaks.Find(joined, next, cut));
        var end = StandardSpeechBreaks.Find(next.AsSpan(cut), next + " early", cut);
        Assert.Equal(repaired, next[cut..end]);
    }

    [Fact]
    public void Standard_context_keeps_a_pair_intact_at_the_first_backlog_cut()
    {
        const string head = "Our lecture explored the differences";
        const string first = head + " between urban areas and rural areas in several parts of Asia";
        var cut = StandardSpeechBreaks.Find(first, first + " today", 0, 0, out var original);
        Assert.Equal(head, first[..cut]);
        Assert.Equal(head + " between urban areas", first[..original]);
    }

    [Theory]
    [InlineData("Our group went out shopping", " for the spring", " festival. We stayed longer")]
    [InlineData("All guests arrived in time", " for my annual", " lecture, then left early")]
    [InlineData("We met near the library", " at its old", " entrance. Today we left")]
    [InlineData("Our friends often arrive early", " near the library", " entrance. We walked back")]
    [InlineData("The guard asked us to hand over", " the visitor", " badge. We walked back")]
    [InlineData("The client requested a complete make-over", " for the spring", " festival. We stayed longer")]
    [InlineData("The director moved the camera close-up", " for the final", " shot. Then we left")]
    public void Standard_context_keeps_one_unconfirmed_noun_with_its_modifier(
        string prefix, string modifier, string next)
    {
        var first = prefix + modifier;
        var current = first + next;
        int cut = StandardSpeechBreaks.Find(first, current, 0);
        Assert.Equal(prefix, current[..cut]);
    }

    [Theory]
    [InlineData("At lunchtime we sat down for the spring festival", ". Today we left")]
    [InlineData("The students went out to visit a local farm", ". All guests returned")]
    [InlineData("Students gathered for a reading of my Italian cookbook", ". today we start")]
    [InlineData("Do your friends listen to the radio all the time", " to")]
    [InlineData("Does your team actually have to work all the time", " without")]
    public void Standard_context_sends_the_stable_last_word_when_the_period_arrives(string first, string next)
    {
        Assert.Equal(first.Length, StandardSpeechBreaks.Find(first, first + next, 0));
    }

    [Theory]
    [InlineData(" with my Italian", " is better today")]
    [InlineData(" near the library", " where we met")]
    [InlineData(" near the library", " in the park")]
    [InlineData(" near the library", " June. We walked back")]
    [InlineData(" on the morning", " train-ticket. We arrived late")]
    public void Standard_context_preserves_an_ordinary_word_boundary(string ending, string tail)
    {
        var first = "Our friends often arrive early" + ending;
        Assert.Equal(first.Length, StandardSpeechBreaks.Find(first, first + tail, 0));
    }

    [Theory]
    [InlineData("Everyone in the group decided to turn around", " a minute later.")]
    [InlineData("We all wanted to take a look around", " the station before lunch.")]
    [InlineData("We watched the wheels spin around and around", " a hundred times.")]
    public void Standard_context_keeps_a_phrasal_verb_together(string first, string next) =>
        Assert.Equal(first.Length, StandardSpeechBreaks.Find(first, first + next, 0));

    [Theory]
    [InlineData("Students gathered for a reading of my Italian cookbook", ". today", "")]
    [InlineData("The group met in front of the old library", ". next", "")]
    [InlineData("Do your friends listen to the radio all the time", "-saving tips", "Do your friends listen to the radio")]
    [InlineData("Do your friends listen to the radio all the time", " zones", "Do your friends listen to the radio")]
    [InlineData("Did the payroll system properly record and process all the time", " a", "Did the payroll system properly record and process")]
    [InlineData("Did the payroll system properly record and process all the time", " an", "Did the payroll system properly record and process")]
    [InlineData("Do your friends listen to the radio all the other", " interesting shows", "Do your friends listen to the radio")]
    public void Standard_context_does_not_promote_an_unconfirmed_ending(string first, string next, string expected)
    {
        string text = first + next;
        Assert.Equal(expected, text[..StandardSpeechBreaks.Find(first, text, 0)]);
    }

    [Theory]
    [InlineData("We left early,", " Our group went out shopping for the spring", " festival. We stayed longer",
        "Our group went out shopping", true)]
    [InlineData("We left early.", " These are all the things we can live without", ". Today we left",
        "These are all the things we can live without", false)]
    [InlineData("We left early.", " Our students can all now practice their Italian", " without leaving home",
        "Our students can all now practice their Italian", false)]
    public async Task Standard_context_keeps_the_early_window_after_moving_a_boundaryAsync(
        string prefix, string phrase, string suffix, string expected, bool pause)
    {
        var factory = await FreshFactoryAsync();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Light);
        using var model = factory.StandardSocket;
        using var socket = await OpenStandardAsync(factory, http, model);
        await DraftAsync(socket, model, prefix);
        await DraftAsync(socket, model, prefix + phrase);
        await CaptionAsync(socket, 1, prefix + phrase, "translated", false);
        var pcm = Enumerable.Repeat((byte)24, 720 * 32).ToArray();
        if (pause) Array.Clear(pcm, 240 * 32, 80 * 32);
        await socket.SendBinaryAsync(pcm);
        await model.ReceiveAsync(new ArraySegment<byte>(new byte[pcm.Length]), CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(5));
        await ConfirmAudioProgressAsync(socket, model);
        string text = prefix + phrase + suffix;
        var words = new[]
        {
            new { text = prefix, begin_time = 0, end_time = 200 },
            new { text = phrase, begin_time = 200, end_time = 400 },
            new { text = suffix, begin_time = 400, end_time = 720 }
        };
        await model.SendTextAsync(JsonSerializer.Serialize(new
        {
            header = new { @event = "result-generated" },
            payload = new { output = new { sentence = new { sentence_id = 1, text, words } } }
        }));
        await CaptionAsync(socket, 1, text, "translated", false);
        await CaptionAsync(socket, 1, text, "translatedtranslated", false);
        Assert.Equal([prefix, expected], factory.Upstream.Calls.Select(c => ReadPhrase(c.Body)));
        await FinishPreviewSessionAsync(socket, model);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Standard_context_respects_the_original_window_after_a_failed_preview(bool pause)
    {
        const string prefix = "We left early,";
        const string failed = " We missed the train.";
        const string head = " Our group went out shopping";
        const string first = prefix + failed + head + " for the spring";
        const string current = first + " festival. We stayed longer";
        var line = new StandardSpeechSentence(1, "zh");
        line.Update(first, false, 0);
        line.Append(prefix.Length, "已译");
        line.RejectPreview(failed);
        int end = line.Update(current, false, pause ? first.Length : 0);
        Assert.Equal(current, line.DraftText);
        Assert.Equal((failed + head).Trim(), line.Untranslated(end).Input);
        Assert.Equal(pause, line.IsFastBoundary(end));
        Assert.Equal(end, line.FindStableTail(first));
        Assert.Equal(pause, line.IsFastBoundary(end));
    }

    [Theory]
    [InlineData("")]
    [InlineData("A short note.")]
    public void Standard_context_uses_only_the_matched_prefix_after_a_long_draft_shrinks(string prefix)
    {
        var line = new StandardSpeechSentence(1, "zh");
        string old = prefix + " We walked through the old station and visited the outdoor market in the city.";
        line.Update(old, false, 0);
        if (prefix.Length > 0) line.Append(prefix.Length, "提示。");
        line.Append(old.Length, "旧稿。");

        string corrected = prefix + " These are all the things we can live without";
        line.Update(corrected, false, 0);
        string text = corrected + ". Today we left";
        int cut = line.Update(text, false, 0);
        Assert.True(line.IsAligned);
        Assert.Equal(prefix.Length, line.TranslatedThrough);
        Assert.Equal(text, line.DraftText);
        Assert.Equal(corrected.Length, cut);
        Assert.True(line.IsFastBoundary(cut));
    }

    [Fact]
    public async Task Standard_context_long_introduction_still_has_a_bounded_previewAsync()
    {
        var factory = await FreshFactoryAsync();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Light);
        using var model = factory.StandardSocket;
        using var socket = await OpenStandardAsync(factory, http, model);
        const string head = "Hello everyone, I'm Pat and today I'll explain";
        const string tail = " how we found the lost ticket at the station.";
        await DraftAsync(socket, model, head + tail);
        const string full = head + tail + " Listen carefully.";
        await DraftAsync(socket, model, full);
        await CaptionAsync(socket, 1, full, "translated", false);
        Assert.Equal(head, ReadPhrase(Assert.Single(factory.Upstream.Calls).Body));
        await model.SendTextAsync(RecognitionFrame(full, true));
        await CaptionAsync(socket, 1, full, "translated", false);
        await CaptionAsync(socket, 1, full, "translatedtranslated", true);
        await FinishPreviewSessionAsync(socket, model);
        Assert.Equal([head, full[head.Length..].Trim()], factory.Upstream.Calls.Select(c => ReadPhrase(c.Body)));
    }

    [Theory]
    [InlineData("Hi friends, my", " na")]
    [InlineData("Hello class, I", " a")]
    [InlineData("Hey there, it", " i")]
    public void Standard_context_preserves_a_partially_recognized_introduction(string first, string more) =>
        Assert.Equal(0, StandardSpeechBreaks.Find(first, first + more, 0));

    [Theory]
    [InlineData("Hello there,", " take a seat")]
    [InlineData("After lunch,", " it's time to leave")]
    [InlineData("Friends gathered at the hall,", " my name was on the list")]
    [InlineData("Hi everyone!", " I'm June")]
    [InlineData("Hello everyone,", " I asked for water")]
    [InlineData("Hi there,", " my nap was short")]
    public void Standard_context_preserves_other_early_breaks(string phrase, string more) =>
        Assert.Equal(phrase.Length, StandardSpeechBreaks.Find(phrase, phrase + more, 0));
}
