using System.Net;
using System.Net.WebSockets;
using System.Text.Json;
using FastTranslation.Server.Domain;
using FastTranslation.Server.Gateway;
using Xunit;

namespace FastTranslation.Server.Tests;

public sealed partial class LiveTranslationTests
{
    [Fact]
    public void Standard_joined_draft_keeps_raw_text_and_releases_the_corrected_opening()
    {
        var line = new StandardSpeechSentence(1, "zh");
        const string head = "We picked the hill, the or";
        const string joined = head + "bit of a new planet";
        line.Update(head, false, head.Length);
        Assert.Equal(0, line.Update(joined, false, head.Length));
        Assert.Equal(head, line.DraftText);
        Assert.Equal(joined, line.Text);
        Assert.Equal(0, line.Update(joined + " on our", false, head.Length));
        Assert.Equal(0, line.FindStableTail(joined));
        const string corrected = head + " A new planet in our sky";
        int cut = line.Update(corrected, false, head.Length);
        Assert.Equal("We picked the hill,", line.Untranslated(cut).Input);
        Assert.True(line.IsFastBoundary(cut));
        Assert.Equal(corrected, line.DraftText);
        line.Append(cut, "我们选了山丘，");
        Assert.Equal("A new planet in our sky", line.Untranslated(corrected.Length).Input);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(1, false)]
    public void Standard_joined_word_does_not_delay_the_previous_sentence_or_hide_a_final(int pause, bool final)
    {
        var line = new StandardSpeechSentence(1, "zh");
        const string first = "We have arrived.";
        const string old = first + " Come home";
        const string next = old + "ward after lunch";
        line.Update(old, false, 0);
        var cut = line.Update(next, final, pause * old.Length);
        if (!final) Assert.Equal(first.Length, cut);
        Assert.Equal(final || pause == 0 ? next : old, line.DraftText);
        if (final || pause == 0) return;
        line.Update(next + " tomorrow", false, old.Length);
        const string full = next + " tomorrow evening";
        line.Update(full, false, old.Length);
        Assert.Equal(full, line.DraftText);
        line.Update(full, true, old.Length);
        Assert.Equal(full, line.DraftText);
    }

    [Fact]
    public void Standard_pause_ignores_leading_silence_and_unaligned_word_times()
    {
        const string source = "Hello, the new student";
        var pause = new StandardSpeechPause();
        var quiet = new byte[80 * 32];
        var speech = Enumerable.Repeat((byte)24, quiet.Length).ToArray();
        var aligned = JsonSerializer.SerializeToElement(new
        {
            words = new[] { new { text = "Hello", punctuation = ",", begin_time = 0, end_time = 250 } }
        });
        pause.Observe(quiet, 0);
        pause.Observe(speech, quiet.Length);
        Assert.Equal(0, pause.WordEnd(source, aligned));
        pause.Observe(quiet, 2 * quiet.Length);
        pause.Observe(speech, 3 * quiet.Length);
        Assert.Equal(5, pause.WordEnd(source, aligned));
        Assert.Equal(0, pause.WordEnd("Other, words", aligned));
        Assert.Equal(0, pause.WordEnd(source, default));
        var malformed = JsonSerializer.SerializeToElement(new
        {
            words = new[] { new { text = "Hello", begin_time = "unknown", end_time = 250 } }
        });
        Assert.Equal(0, pause.WordEnd(source, malformed));
    }

    [Theory]
    [InlineData(80, 230, "and the", "a", true)]
    [InlineData(80, 230, "and the", "A", true)]
    [InlineData(80, 230, "the or", "A", true)]
    [InlineData(80, 230, "the or", "train", false)]
    [InlineData(80, 230, "and the", "train", false)]
    [InlineData(80, 230, "from", "the", false)]
    [InlineData(80, 1800, "and the", "a", false)]
    [InlineData(0, 230, "and the", "a", false)]
    public async Task Standard_keeps_an_interrupted_tail_out_of_the_next_phrase(
        int quietMs, int wordBegin, string fragment, string nextWord, bool separate)
    {
        using var factory = new LiveFactory();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Light);
        using var model = factory.StandardSocket;
        using var socket = await OpenStandardAsync(factory, http, model);
        // 已有短译时，仅给确认的中断 1 秒音频，落在 700 和 1400 ms 两个窗口之间。
        const string intro = "Take a seat.";
        var prefix = separate ? intro + " " : "";
        var translated = separate ? "translated" : "";
        if (separate)
        {
            await DraftAsync(socket, model, intro);
            await DraftAsync(socket, model, prefix + "We");
            await CaptionAsync(socket, 1, prefix + "We", translated, false);
        }
        // 两侧有声音，静音跨 PCM 包。没有播放器事件，不能靠大写或词间空格猜切换。
        var pcm = Enumerable.Repeat((byte)24, 32000).ToArray();
        Array.Clear(pcm, 240 * 32, quietMs * 32);
        foreach (var packet in pcm.Chunk(1280))
        {
            await socket.SendBinaryAsync(packet);
            await model.ReceiveAsync(new ArraySegment<byte>(new byte[1280]), CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(5));
        }
        var first = prefix + "We reached the station,";
        var old = first + " " + fragment;
        var opening = " " + nextWord + " new route";
        var full = old + opening + " opened.";
        await DraftAsync(socket, model, old + opening.ToLowerInvariant(), translated);
        var words = new[]
        {
            new { text = first, begin_time = 10, end_time = 200 },
            new { text = " " + fragment, begin_time = wordBegin, end_time = wordBegin + 180 },
            new { text = full[old.Length..], begin_time = 425, end_time = 490 }
        };
        await model.SendTextAsync(JsonSerializer.Serialize(new
        {
            header = new { @event = "result-generated" },
            payload = new { output = new { sentence = new { sentence_id = 1, text = full, words } } }
        }));
        await CaptionAsync(socket, 1, full, translated, false);
        translated += "translated";
        var caption = await CaptionAsync(socket, 1, full, translated, false);
        bool filtered = separate && fragment == "the or";
        var expected = separate && !filtered ? old : first;
        Assert.Equal(expected.Length, caption.GetProperty("sourceStart").GetInt32());
        await model.SendTextAsync(RecognitionFrame(full, true));
        await CaptionAsync(socket, 1, full, translated, false);
        await CaptionAsync(socket, 1, full, translated + "translated", true);
        await FinishPreviewSessionAsync(socket, model);
        var calls = factory.Upstream.Calls.Select(x => ReadPhrase(x.Body));
        var rest = filtered ? old.Length : expected.Length;
        Assert.Equal([expected[prefix.Length..], full[rest..].Trim()], calls.Skip(separate ? 1 : 0));
    }

    [Theory]
    [InlineData("the or", "bit", " A new season", true)]
    [InlineData("the or", "bit", " A B test", true)]
    [InlineData("the or", "bit", " a quiet train", false)]
    [InlineData("the or", "bit", " Alice", false)]
    [InlineData("we or", "bit", " A new season", false)]
    [InlineData("the", "me", " A new season", false)]
    public void Standard_requires_a_timed_interruption_when_recognition_splits_a_glued_word(
        string fragment, string attached, string correction, bool interrupt)
    {
        const string head = "We chose a place,";
        var old = head + " " + fragment;
        var draft = old + attached + " appeared";
        Assert.Equal(head.Length, StandardSpeechBreaks.Find(draft, old + correction, 0));
        int end = StandardSpeechBreaks.Find(draft, old + correction, 0, old.Length, out int movedFrom);
        Assert.Equal(head.Length, end);
        Assert.Equal(interrupt ? old.Length : 0, movedFrom);
    }

    [Theory]
    [InlineData("The new lock", ", including its frame, has arrived.")]
    [InlineData("If we arrive at", " the station early")]
    [InlineData("When you reach the exit", ",")]
    [InlineData("They built a small house with", " which materials?")]
    [InlineData("They scheduled the meeting for 12", ".45 today")]
    [InlineData("The local guide is Dr", ". Green")]
    [InlineData("The guest speaker is Prof", ". Smith from Denver.")]
    [InlineData("We asked Mr J", ". Smith for help.")]
    [InlineData("The second train leaves at 14", ":30 today.")]
    [InlineData("The second train leaves at 14", ": 30 today.")]
    [InlineData("The website is example", ".com today.")]
    [InlineData("Do the new visitors", ". Have a ticket?")]
    [InlineData("We left the book on", ". The desk")]
    [InlineData("The last train stops", ".")]
    [InlineData("The recipe takes twentyminutes", ". The")]
    [InlineData("Planning a city tour", ": W")]
    [InlineData("The author joined Orion Inc", ". Last year")]
    [InlineData("Learn how to sail", "... later.")]
    [InlineData("They went to the park", ". with someone")]
    [InlineData("Inside the house", ", including the garden")]
    [InlineData("The class meets at", ": What time?")]
    [InlineData("This is the result", ":")]
    [InlineData("The score is seven", ": three.")]
    [InlineData("In a small town", ",")]
    [InlineData("In an old", ", a")]
    [InlineData("In the past", ", an")]
    [InlineData("On the far shore", ", the")]
    [InlineData("We spoke to Lieut", ". Taylor this morning.")]
    [InlineData("We spoke to capt", ". Taylor this morning.")]
    [InlineData("We spoke to lieut", ". Taylor this morning.")]
    [InlineData("We contacted prof", ". Smith from Denver.")]
    public void Standard_opening_does_not_commit_an_incomplete_phrase(string previous, string change)
    {
        Assert.Equal(0, StandardSpeechBreaks.Find(previous, previous + change, 0));
    }

    [Theory]
    [InlineData("When we travel together", ", are we ready to leave?", "When we travel together")]
    [InlineData("Do they practice their new skills", " without reading the notes?", "Do they practice their new skills")]
    [InlineData("Do the staff still work at the station every single day", "? We are moving.", "Do the staff still work at the station every single day")]
    [InlineData("Practical Geography 42", ": What makes a mountain?", "Practical Geography 42")]
    [InlineData("The town is quiet", ". Everyone is sleeping.", "The town is quiet")]
    [InlineData("We watched the kite", ". It was red.", "We watched the kite")]
    public async Task Standard_translates_stable_opening_without_waiting_an_extra_frame(
        string previous, string added, string phrase)
    {
        using var factory = new LiveFactory();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Light);
        using var model = factory.StandardSocket;
        using var socket = await OpenStandardAsync(factory, http, model);
        await DraftAsync(socket, model, previous);
        var current = previous + added;
        await DraftAsync(socket, model, current);
        var first = await CaptionAsync(socket, 1, current, "translated", false);
        Assert.Equal(phrase, ReadPhrase(Assert.Single(factory.Upstream.Calls).Body));
        var tail = added.TrimStart(',', '?', '.', ':', ' ');
        Assert.Equal(tail, current[first.GetProperty("sourceStart").GetInt32()..].Trim());
        await model.SendTextAsync(RecognitionFrame(current, true));
        await CaptionAsync(socket, 1, current, "translated", false);
        await CaptionAsync(socket, 1, current, "translatedtranslated", true);
        await FinishPreviewSessionAsync(socket, model);
        Assert.Equal([phrase, tail], factory.Upstream.Calls.Select(c => ReadPhrase(c.Body)));
    }

    [Theory]
    [InlineData("We spoke to Capt", ". John Smith", ". John Smith")]
    [InlineData("In an old", ", a", ", abandoned house, we found a map.")]
    public async Task Standard_ambiguous_opening_waits_and_translates_the_whole_final_once(
        string opening, string draft, string suffix)
    {
        using var factory = new LiveFactory();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Light);
        using var model = factory.StandardSocket;
        using var socket = await OpenStandardAsync(factory, http, model);
        await DraftAsync(socket, model, opening);
        await DraftAsync(socket, model, opening + draft);
        var full = opening + suffix;
        await model.SendTextAsync(RecognitionFrame(full, true));
        await CaptionAsync(socket, 1, full, "", false);
        await CaptionAsync(socket, 1, full, "translated", true);
        await FinishPreviewSessionAsync(socket, model);
        Assert.Equal(full, ReadPhrase(Assert.Single(factory.Upstream.Calls).Body));
    }

    [Fact]
    public void Standard_unconfirmed_comma_preserves_the_next_frames_timed_interruption()
    {
        var line = new StandardSpeechSentence(1, "zh");
        const string opening = "In a small town";
        const string interrupted = opening + ", the or";
        Assert.Equal(0, line.Update(opening, false, 0));
        Assert.Equal(0, line.Update(interrupted + " a new route", false, 0));
        int end = line.Update(interrupted + " A new route opened.", false, interrupted.Length);
        Assert.Equal(opening.Length + 1, end);
        Assert.True(line.IsFastBoundary(end));
    }

    [Theory]
    [InlineData("Do the new residents.", " Have access to parking?", "Do the new residents have access to parking?")]
    [InlineData("Does a young child,", " need an adult?", "Does a young child need an adult?")]
    [InlineData("Do you agree?", " Have a seat.", "Do you agree?")]
    [InlineData("Do your best.", " Have a safe trip.", "Do your best.")]
    [InlineData("Do not stop.", " Have a plan.", "Do not stop.")]
    [InlineData("We reached the garden.", " Have a look.", "We reached the garden.")]
    public async Task Standard_keeps_a_short_question_with_its_predicate(string first, string rest, string expected)
    {
        using var factory = new LiveFactory();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Light);
        using var model = factory.StandardSocket;
        using var socket = await OpenStandardAsync(factory, http, model);
        var sentence = first + rest;
        await DraftAsync(socket, model, sentence);
        await DraftAsync(socket, model, sentence + " Next");
        await CaptionAsync(socket, 1, sentence + " Next", "translated", false);
        Assert.Equal(expected, ReadPhrase(Assert.Single(factory.Upstream.Calls).Body));
    }

    [Fact]
    public async Task Standard_translates_only_stable_additions_and_keeps_one_bill_for_the_audio()
    {
        using var factory = new LiveFactory(withCheckout: true);
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Standard);
        using var model = factory.StandardSocket;
        using var socket = await OpenStandardAsync(factory, http, model);
        await SendSpeechSampleAsync(socket, model);
        const string first = "The lamp is green.", second = "Buses can go.", last = "Cross carefully.";
        factory.Upstream.Responder = (_, body) => PhraseResponse(ReadPhrase(body) switch
        {
            first => "绿灯亮了。",
            second => "公交车可以通行。",
            last => "小心过街。",
            _ => "unexpected"
        });
        await DraftAsync(socket, model, first + " Bu");
        Assert.Empty(factory.Upstream.Calls);
        var two = first + " " + second + " Cro";
        await DraftAsync(socket, model, two);
        var early = await CaptionAsync(socket, 1, two, "绿灯亮了。", false);
        Assert.Equal(first.Length, early.GetProperty("sourceStart").GetInt32());
        Assert.Equal("绿灯亮了。".Length, early.GetProperty("targetStart").GetInt32());

        var all = first + " " + second + " " + last;
        await AdvanceAudioAsync(socket, model);
        await DraftAsync(socket, model, all, "绿灯亮了。");
        const string partial = "绿灯亮了。公交车可以通行。";
        await CaptionAsync(socket, 1, all, partial, false);
        await socket.SendTextAsync("""{"type":"stop"}""");
        await ReadStandardActionAsync(model, "finish-task");
        await model.SendTextAsync(RecognitionFrame(all, true));
        await model.SendTextAsync(RecognitionFrame(all, true));
        await model.SendTextAsync("""{"header":{"event":"task-finished"}}""");

        await CaptionAsync(socket, 1, all, partial, false);
        var final = await CaptionAsync(socket, 1, all, partial + "小心过街。", true);
        Assert.Equal(partial.Length, final.GetProperty("targetStart").GetInt32());
        Assert.Equal(8, (await ReceiveAsync(socket, "usage")).GetProperty("seconds").GetInt32());
        await ReceiveAsync(socket, "finished");
        Assert.Equal([first, second, last], factory.Upstream.Calls.Select(c => ReadPhrase(c.Body)));
        Assert.Equal(400, (await UsageAsync(http)).UsedMonthlyChars);
    }

    [Fact]
    public async Task Standard_keeps_receiving_drafts_and_discards_a_late_translation_of_revised_words()
    {
        using var factory = new LiveFactory();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Light);
        using var model = factory.StandardSocket;
        using var socket = await OpenStandardAsync(factory, http, model);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        factory.Upstream.BeforeReplyAsync = (_, ct) =>
        {
            entered.TrySetResult();
            return release.Task.WaitAsync(ct);
        };
        factory.Upstream.Responder = (_, body) => PhraseResponse(ReadPhrase(body).Contains("red", StringComparison.Ordinal)
            ? "旧结果" : "拿蓝色杯子，然后坐下。");
        const string revised = "Take the blue cup. Then sit down.";
        await DraftAsync(socket, model, "Take the red cup. Th");
        await DraftAsync(socket, model, "Take the red cup. Then");
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(4));
        try
        {
            await DraftAsync(socket, model, "Take the blue cup. Then sit");
            Assert.Single(factory.Upstream.Calls);
        }
        finally
        {
            release.TrySetResult();
        }
        await model.SendTextAsync(RecognitionFrame(revised, true));
        await CaptionAsync(socket, 1, revised, "", false);
        await CaptionAsync(socket, 1, revised, "拿蓝色杯子，然后坐下。", true);
        Assert.Equal(2, factory.Upstream.Calls.Count);
    }

    [Theory]
    [InlineData("The patient gardener walks through the western gate", " to collect tools")]
    [InlineData("今天清晨我们乘坐第一班列车前往海边", "看日出")]
    public async Task Standard_can_commit_a_word_safe_prefix_without_punctuation(string phrase, string tail)
    {
        using var factory = new LiveFactory();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Light);
        using var model = factory.StandardSocket;
        using var socket = await OpenStandardAsync(factory, http, model);
        await DraftAsync(socket, model, phrase);
        await DraftAsync(socket, model, phrase + tail);
        var partial = await CaptionAsync(socket, 1, phrase + tail, "translated", false);
        var sent = ReadPhrase(Assert.Single(factory.Upstream.Calls).Body);
        Assert.StartsWith(sent, phrase, StringComparison.Ordinal);
        Assert.True(sent.Length > 5);
        Assert.Equal(sent.Length, partial.GetProperty("sourceStart").GetInt32());
        if (phrase.Contains(' ')) Assert.True(sent.Length == phrase.Length || phrase[sent.Length] == ' ');
    }

    [Fact]
    public async Task Standard_keeps_a_mixed_language_pause_without_requiring_a_space_before_English()
    {
        using var factory = new LiveFactory();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Light);
        using var model = factory.StandardSocket;
        using var socket = await OpenStandardAsync(factory, http, model);
        const string first = "次の駅は港です。";
        const string tail = "Next stop.";
        const string final = first + tail;
        await DraftAsync(socket, model, first + "Next");
        await DraftAsync(socket, model, final);
        var caption = await CaptionAsync(socket, 1, final, "translated", false);
        Assert.Equal(first.Length, caption.GetProperty("sourceStart").GetInt32());
        await model.SendTextAsync(RecognitionFrame(final, true));
        await CaptionAsync(socket, 1, final, "translated", false);
        await CaptionAsync(socket, 1, final, "translatedtranslated", true);
        await FinishPreviewSessionAsync(socket, model);
        Assert.Equal([first, tail], factory.Upstream.Calls.Select(c => ReadPhrase(c.Body)));
    }

    [Fact]
    public async Task Standard_keeps_the_confirmed_pair_when_the_final_only_adds_punctuation()
    {
        using var factory = new LiveFactory();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Light);
        using var model = factory.StandardSocket;
        using var socket = await OpenStandardAsync(factory, http, model);
        const string phrase = "We finally found the right platform this morning";
        const string draft = phrase + " in the city";
        const string final = phrase + ".";
        await DraftAsync(socket, model, phrase);
        await DraftAsync(socket, model, draft);
        await CaptionAsync(socket, 1, draft, "translated", false);
        await model.SendTextAsync(RecognitionFrame(final, true));
        await CaptionAsync(socket, 1, final, "translated", false);
        var done = await CaptionAsync(socket, 1, final, "translated", true);
        Assert.Equal(0, done.GetProperty("sourceStart").GetInt32());
        Assert.Equal(0, done.GetProperty("targetStart").GetInt32());
        Assert.Equal(phrase, ReadPhrase(Assert.Single(factory.Upstream.Calls).Body));
    }

    [Fact]
    public async Task Standard_does_not_translate_repetitions_or_split_a_changing_decimal()
    {
        using var factory = new LiveFactory();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Light);
        using var model = factory.StandardSocket;
        using var socket = await OpenStandardAsync(factory, http, model);
        const string final = "It weighs 13.76 kg.";
        await DraftAsync(socket, model, "It weighs 13.7");
        await DraftAsync(socket, model, "It weighs 13.75");
        await DraftAsync(socket, model, "It weighs 13.76");
        await model.SendTextAsync(RecognitionFrame(final, true));
        await CaptionAsync(socket, 1, final, "", false);
        await CaptionAsync(socket, 1, final, "translated", true);
        Assert.Equal(final, ReadPhrase(Assert.Single(factory.Upstream.Calls).Body));
    }

    [Fact]
    public async Task Standard_a_failed_tail_preserves_the_last_good_translation_and_final_source()
    {
        using var factory = new LiveFactory();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Standard);
        using var model = factory.StandardSocket;
        using var socket = await OpenStandardAsync(factory, http, model);
        const string stable = "Clear the table.";
        const string final = stable + " Stack the cups.";
        await DraftAsync(socket, model, stable);
        await DraftAsync(socket, model, stable + " Stack");
        await CaptionAsync(socket, 1, stable + " Stack", "translated", false);
        factory.Upstream.Responder = (_, _) => StubUpstreamHandler.Json("{}", HttpStatusCode.BadRequest);
        await model.SendTextAsync(RecognitionFrame(final, true));
        await CaptionAsync(socket, 1, final, "translated", false);
        var failed = await CaptionAsync(socket, 1, final, "translated", true);
        Assert.Equal(stable.Length, failed.GetProperty("sourceStart").GetInt32());
        Assert.Equal("translated".Length, failed.GetProperty("targetStart").GetInt32());
        Assert.Equal([stable, "Stack the cups."], factory.Upstream.Calls.Select(c => ReadPhrase(c.Body)));
    }

    [Fact]
    public async Task Standard_waits_for_the_object_of_a_preposition_instead_of_cutting_before_it()
    {
        using var factory = new LiveFactory();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Light);
        using var model = factory.StandardSocket;
        using var socket = await OpenStandardAsync(factory, http, model);
        const string incomplete = "Every weekday the courier delivers fresh flowers to";
        const string complete = incomplete + " our office,";
        await DraftAsync(socket, model, incomplete);
        await DraftAsync(socket, model, complete + " usually");
        await DraftAsync(socket, model, complete + " usually at noon");
        await CaptionAsync(socket, 1, complete + " usually at noon", "translated", false);
        Assert.Equal(complete, ReadPhrase(Assert.Single(factory.Upstream.Calls).Body));
    }

    [Fact]
    public async Task Standard_corrects_only_the_changed_suffix_of_an_already_translated_sentence()
    {
        using var factory = new LiveFactory();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Light);
        using var model = factory.StandardSocket;
        using var socket = await OpenStandardAsync(factory, http, model);
        const string part = "Find your ticket.";
        const string changed = "Get on the tram.";
        const string settled = "Get on the train. Keep the ticket.";
        factory.Upstream.Responder = (_, body) => PhraseResponse(ReadPhrase(body) switch
        {
            part => "找出车票。",
            changed => "上电车。",
            settled => "上火车。收好车票。",
            _ => "unexpected"
        });
        await DraftAsync(socket, model, part);
        await DraftAsync(socket, model, part + " " + changed);
        await CaptionAsync(socket, 1, part + " " + changed, "找出车票。", false);
        var draft = part + " " + changed + " Keep";
        await AdvanceAudioAsync(socket, model);
        await DraftAsync(socket, model, draft, "找出车票。");
        await CaptionAsync(socket, 1, draft, "找出车票。上电车。", false);

        var final = part + " " + settled;
        await model.SendTextAsync(RecognitionFrame(final, true));
        await CaptionAsync(socket, 1, final, "找出车票。上火车。收好车票。", true);
        Assert.Equal([part, changed, settled], factory.Upstream.Calls.Select(c => ReadPhrase(c.Body)));
    }

    [Theory]
    [InlineData("Field Notes 84.", "Field notes 84.")]
    [InlineData("Travel Journal:", "Travel journal:")]
    [InlineData("Workshop Guide 87:", "Workshop guide 87.")]
    [InlineData("For example,", "For example")]
    [InlineData("“Let us go!”", "“Let us go.”")]
    [InlineData("Close the gate.", "Close the gate.”")]
    public async Task Standard_commits_an_early_heading_and_keeps_it_after_formatting_changes(string heading, string revised)
    {
        using var factory = new LiveFactory();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Light);
        using var model = factory.StandardSocket;
        using var socket = await OpenStandardAsync(factory, http, model);
        const string question = "How far is the lake?";
        const string tail = "A short walk.";
        factory.Upstream.Responder = (_, body) => PhraseResponse(ReadPhrase(body) switch
        {
            question => "湖有多远？",
            tail => "走几步就到。",
            _ => "标题。"
        });
        var draft = heading + " " + question;
        await DraftAsync(socket, model, heading + " How far");
        await DraftAsync(socket, model, draft);
        await CaptionAsync(socket, 1, draft, "标题。", false);
        await AdvanceAudioAsync(socket, model);
        var updated = revised + " " + question + " A";
        await DraftAsync(socket, model, updated, "标题。");
        var added = await CaptionAsync(socket, 1, updated, "标题。湖有多远？", false);
        Assert.Equal(revised.Length + 1 + question.Length, added.GetProperty("sourceStart").GetInt32());
        // 在第二段也确认后，终稿又恢复第一处标点；后面的两个原文起点都要随之移动。
        var final = heading + " " + question + " " + tail;
        await model.SendTextAsync(RecognitionFrame(final, true));
        await CaptionAsync(socket, 1, final, "标题。湖有多远？", false);
        var done = await CaptionAsync(socket, 1, final, "标题。湖有多远？走几步就到。", true);
        Assert.Equal(heading.Length + 1 + question.Length, done.GetProperty("sourceStart").GetInt32());
        await FinishPreviewSessionAsync(socket, model);
        Assert.Equal([heading, question, tail], factory.Upstream.Calls.Select(c => ReadPhrase(c.Body)));
    }

    [Fact]
    public async Task Standard_remaps_a_pending_translation_if_only_the_pause_was_removed()
    {
        using var factory = new LiveFactory();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Light);
        using var model = factory.StandardSocket;
        using var socket = await OpenStandardAsync(factory, http, model);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        factory.Upstream.BeforeReplyAsync = (_, ct) =>
        {
            entered.TrySetResult();
            return release.Task.WaitAsync(ct);
        };
        const string head = "After breakfast";
        const string final = head + " we went outside.";
        await DraftAsync(socket, model, head + ", we");
        await DraftAsync(socket, model, head + ", we went");
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(4));
        try
        {
            await DraftAsync(socket, model, final);
        }
        finally
        {
            release.TrySetResult();
        }
        var preview = await CaptionAsync(socket, 1, final, "translated", false);
        Assert.Equal(head.Length, preview.GetProperty("sourceStart").GetInt32());
        await model.SendTextAsync(RecognitionFrame(final, true));
        await CaptionAsync(socket, 1, final, "translated", false);
        await CaptionAsync(socket, 1, final, "translatedtranslated", true);
        await FinishPreviewSessionAsync(socket, model);
        Assert.Equal([head + ",", "we went outside."], factory.Upstream.Calls.Select(c => ReadPhrase(c.Body)));
    }

    [Theory]
    [InlineData("Write US.", "Write us. We will reply.")]
    [InlineData("Check item 12.", "Check item 12.5 first.")]
    public async Task Standard_retranslates_a_changed_initialism_or_number_in_the_final(string first, string final)
    {
        using var factory = new LiveFactory();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Light);
        using var model = factory.StandardSocket;
        using var socket = await OpenStandardAsync(factory, http, model);

        factory.Upstream.Responder = (_, body) =>
            PhraseResponse(ReadPhrase(body) == first ? "初译。" : "修订后的译文。");
        await DraftAsync(socket, model, first);
        await DraftAsync(socket, model, first + " We");
        await CaptionAsync(socket, 1, first + " We", "初译。", false);
        await model.SendTextAsync(RecognitionFrame(final, true));
        await CaptionAsync(socket, 1, final, "修订后的译文。", true);
        await FinishPreviewSessionAsync(socket, model);
        Assert.Equal([first, final], factory.Upstream.Calls.Select(c => ReadPhrase(c.Body)));
    }

    [Theory]
    [InlineData("We moved the old library upstairs yesterday", " although", " the work continues today")]
    [InlineData("We reached the old observatory above the valley", " where visitors and staff", " are always welcome")]
    [InlineData("The crew found a leak beneath the bridge", " which the two inspectors", " had already reported")]
    [InlineData("Our evening session ends soon,", " and all guests, including local residents,", " must leave by noon")]
    public async Task Standard_uses_an_earlier_boundary_in_the_same_draft_instead_of_splitting_a_predicate(
        string head, string subject, string predicate)
    {
        using var factory = new LiveFactory();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Light);
        using var model = factory.StandardSocket;
        using var socket = await OpenStandardAsync(factory, http, model);
        factory.Upstream.Responder = (_, body) => PhraseResponse(ReadPhrase(body) == head ? "前段。" : "后段。");
        var draft = head + subject + predicate;
        await DraftAsync(socket, model, head + subject);
        await DraftAsync(socket, model, draft);

        // 不发第三帧或补送音频：必须在原有短译机会直接交付完整前段。
        var early = await CaptionAsync(socket, 1, draft, "前段。", false);
        Assert.Equal(head.Length, early.GetProperty("sourceStart").GetInt32());
        var final = draft + ".";
        await model.SendTextAsync(RecognitionFrame(final, true));
        await CaptionAsync(socket, 1, final, "前段。", false);
        await CaptionAsync(socket, 1, final, "前段。后段。", true);
        await FinishPreviewSessionAsync(socket, model);
        Assert.Equal([head, (subject + predicate).Trim() + "."], factory.Upstream.Calls.Select(c => ReadPhrase(c.Body)));
    }

    [Fact]
    public async Task Standard_resumes_after_a_failed_preview_only_when_more_text_is_stable()
    {
        using var factory = new LiveFactory();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Light);
        using var model = factory.StandardSocket;
        using var socket = await OpenStandardAsync(factory, http, model);
        const string first = "Pack the bags.";
        const string rejected = "Check the tickets.";
        const string next = "Board the ferry.";
        const string tail = "Enjoy the ride.";
        factory.Upstream.Responder = (_, body) => ReadPhrase(body) switch
        {
            first => PhraseResponse("装好行李。"),
            rejected => StubUpstreamHandler.Json("{}", HttpStatusCode.BadGateway),
            rejected + " " + next => PhraseResponse("检查船票。登船。"),
            tail => PhraseResponse("旅途愉快。"),
            _ => PhraseResponse("unexpected")
        };
        const string confirmed = "装好行李。";
        const string two = first + " " + rejected;
        await DraftAsync(socket, model, first);
        await DraftAsync(socket, model, two);
        await CaptionAsync(socket, 1, two, confirmed, false);
        await AdvanceAudioAsync(socket, model);
        await DraftAsync(socket, model, two + " Board", confirmed);
        await AdvanceAudioAsync(socket, model);
        await DraftAsync(socket, model, two + " Board the", confirmed);
        const string three = two + " " + next;
        await DraftAsync(socket, model, three, confirmed);
        Assert.Equal([first, rejected], factory.Upstream.Calls.Select(c => ReadPhrase(c.Body)));

        const string final = three + " " + tail;
        const string recovered = confirmed + "检查船票。登船。";
        await DraftAsync(socket, model, final, confirmed);
        await CaptionAsync(socket, 1, final, recovered, false);
        await model.SendTextAsync(RecognitionFrame(final, true));
        await CaptionAsync(socket, 1, final, recovered, false);
        await CaptionAsync(socket, 1, final, recovered + "旅途愉快。", true);
        await FinishPreviewSessionAsync(socket, model);
        Assert.Equal([first, rejected, rejected + " " + next, tail], factory.Upstream.Calls.Select(c => ReadPhrase(c.Body)));
    }

    [Fact]
    public async Task Standard_accepts_a_slow_first_preview_without_waiting_for_the_final()
    {
        using var factory = new LiveFactory();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Light);
        using var model = factory.StandardSocket;
        using var socket = await OpenStandardAsync(factory, http, model);
        factory.Upstream.BeforeReplyAsync = (_, ct) => Task.Delay(TimeSpan.FromMilliseconds(1750), ct);
        const string first = "Wait by the gate.";
        const string draft = first + " Take";
        await DraftAsync(socket, model, first);
        await DraftAsync(socket, model, draft);
        await CaptionAsync(socket, 1, draft, "translated", false);
        await FinishPreviewSessionAsync(socket, model);
        Assert.Equal(first, ReadPhrase(Assert.Single(factory.Upstream.Calls).Body));
    }

    [Fact]
    public async Task Standard_final_does_not_wait_for_the_entire_cold_preview_budget()
    {
        using var factory = new LiveFactory();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Light);
        using var model = factory.StandardSocket;
        using var socket = await OpenStandardAsync(factory, http, model);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        factory.Upstream.BeforeReplyAsync = async (_, ct) =>
        {
            if (factory.Upstream.Calls.Count != 1) return;
            started.SetResult();
            using var registration = ct.Register(() => canceled.TrySetResult());
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
        };
        const string first = "Watch the clock.";
        const string final = first + " Do not wait.";
        await DraftAsync(socket, model, first);
        await DraftAsync(socket, model, first + " Do");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(4));
        await model.SendTextAsync(RecognitionFrame(final, true));
        await CaptionAsync(socket, 1, final, "", false);
        await canceled.Task.WaitAsync(TimeSpan.FromMilliseconds(2500));
        await CaptionAsync(socket, 1, final, "translated", true);
        await FinishPreviewSessionAsync(socket, model);
        Assert.Equal([first, final], factory.Upstream.Calls.Select(c => ReadPhrase(c.Body)));
    }

    [Fact]
    public async Task Standard_does_not_retry_a_rejected_preview_per_frame_and_can_finish_once()
    {
        using var factory = new LiveFactory();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Light);
        using var model = factory.StandardSocket;
        using var socket = await OpenStandardAsync(factory, http, model);
        factory.Upstream.Responder = (_, _) => factory.Upstream.Calls.Count == 1
            ? StubUpstreamHandler.Json("{}", HttpStatusCode.BadRequest) : PhraseResponse("穿好鞋子。系好鞋带。");
        const string first = "Put on your shoes.";
        const string final = first + " Tie the laces.";
        await DraftAsync(socket, model, first);
        await DraftAsync(socket, model, first + " Tie");
        await DraftAsync(socket, model, first + " Tie the");
        await DraftAsync(socket, model, first + " Tie the laces");
        await model.SendTextAsync(RecognitionFrame(final, true));
        await CaptionAsync(socket, 1, final, "", false);
        await CaptionAsync(socket, 1, final, "穿好鞋子。系好鞋带。", true);
        Assert.Equal([first, final], factory.Upstream.Calls.Select(c => ReadPhrase(c.Body)));
    }

    [Fact]
    public async Task Standard_drains_the_latest_stable_tail_after_an_inflight_preview_without_an_extra_draft()
    {
        using var factory = new LiveFactory();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Light);
        using var model = factory.StandardSocket;
        using var socket = await OpenStandardAsync(factory, http, model);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        factory.Upstream.BeforeReplyAsync = (_, ct) =>
        {
            entered.TrySetResult();
            return release.Task.WaitAsync(ct);
        };
        const string first = "Lift the lid.";
        const string second = "Check the seal.";
        const string prefix = first + " " + second;
        const string latest = prefix + " Now";
        try
        {
            await DraftAsync(socket, model, first);
            await DraftAsync(socket, model, first + " Check");
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(4));
            await SendSpeechSampleAsync(socket, model, 25600);
            await DraftAsync(socket, model, prefix);
            await DraftAsync(socket, model, latest);
            Assert.Single(factory.Upstream.Calls);
        }
        finally
        {
            release.TrySetResult();
        }
        await CaptionAsync(socket, 1, latest, "translated", false);
        await CaptionAsync(socket, 1, latest, "translatedtranslated", false);
        Assert.Equal([first, second], factory.Upstream.Calls.Select(c => ReadPhrase(c.Body)));
        await FinishPreviewSessionAsync(socket, model);
    }

    [Fact]
    public async Task Standard_sends_a_stable_comma_clause_after_the_shorter_phrase_window()
    {
        using var factory = new LiveFactory();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Light);
        using var model = factory.StandardSocket;
        using var socket = await OpenStandardAsync(factory, http, model);
        const string first = "Listen closely.";
        const string next = "When the bell rings,";
        const string prefix = first + " " + next;
        await DraftAsync(socket, model, first);
        await DraftAsync(socket, model, prefix);
        await CaptionAsync(socket, 1, prefix, "translated", false);
        await SendSpeechSampleAsync(socket, model);
        await SendSpeechSampleAsync(socket, model, 12800);
        await DraftAsync(socket, model, prefix + " leave", "translated");
        await CaptionAsync(socket, 1, prefix + " leave", "translatedtranslated", false);
        Assert.Equal([first, next], factory.Upstream.Calls.Select(c => ReadPhrase(c.Body)));
        await FinishPreviewSessionAsync(socket, model);
    }

    [Theory]
    [InlineData("Open the map.")]
    [InlineData("“Open the map.”")]
    [InlineData("(Open the map!)")]
    public async Task Standard_previews_the_next_stable_clause_after_a_short_audio_window(string second)
    {
        using var factory = new LiveFactory();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Light);
        using var model = factory.StandardSocket;
        using var socket = await OpenStandardAsync(factory, http, model);
        const string first = "Collect your badge.";
        var prefix = first + " " + second;
        factory.Upstream.Responder = (_, body) => PhraseResponse(ReadPhrase(body) == first ? "领证。" : "展开地图。");
        await DraftAsync(socket, model, first);
        await DraftAsync(socket, model, prefix);
        await CaptionAsync(socket, 1, prefix, "领证。", false);

        await SendSpeechSampleAsync(socket, model, 16000);
        await ConfirmAudioProgressAsync(socket, model);
        await DraftAsync(socket, model, prefix + " We", "领证。");
        // 500 ms 时仍合并；再送 200 ms 原始音频，不靠等待墙钟或等终稿放行。
        await SendSpeechSampleAsync(socket, model, 6400);
        await ConfirmAudioProgressAsync(socket, model);
        var draft = prefix + " We are";
        await DraftAsync(socket, model, draft, "领证。");
        await CaptionAsync(socket, 1, draft, "领证。展开地图。", false);
        Assert.Equal([first, second], factory.Upstream.Calls.Select(c => ReadPhrase(c.Body)));
        await FinishPreviewSessionAsync(socket, model);
    }

    [Fact]
    public async Task Standard_keeps_stable_words_after_a_comma_when_the_next_snapshot_adds_a_period()
    {
        using var factory = new LiveFactory();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Light);
        using var model = factory.StandardSocket;
        using var socket = await OpenStandardAsync(factory, http, model);
        const string sentence = "The parade starts at dawn, just after sunrise";
        const string next = "Bring water.";
        const string full = sentence + ". " + next;
        await DraftAsync(socket, model, sentence);
        await DraftAsync(socket, model, full);
        await CaptionAsync(socket, 1, full, "translated", false);
        await model.SendTextAsync(RecognitionFrame(full, true));
        await CaptionAsync(socket, 1, full, "translated", false);
        await CaptionAsync(socket, 1, full, "translatedtranslated", true);
        await FinishPreviewSessionAsync(socket, model);
        Assert.Equal([sentence, next], factory.Upstream.Calls.Select(c => ReadPhrase(c.Body)));
    }

    [Fact]
    public async Task Standard_fast_window_does_not_separate_a_subject_from_its_parenthetical_and_verb()
    {
        using var factory = new LiveFactory();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Light);
        using var model = factory.StandardSocket;
        using var socket = await OpenStandardAsync(factory, http, model);
        const string first = "Check the inventory.";
        const string next = "The new lock, including its frame, has arrived.";
        const string all = first + " " + next;
        await DraftAsync(socket, model, first);
        await DraftAsync(socket, model, first + " The new lock, including");
        await CaptionAsync(socket, 1, first + " The new lock, including", "translated", false);
        await SendSpeechSampleAsync(socket, model);
        await SendSpeechSampleAsync(socket, model, 6400);
        await DraftAsync(socket, model, all, "translated");
        await model.SendTextAsync(RecognitionFrame(all, true));
        await CaptionAsync(socket, 1, all, "translated", false);
        await CaptionAsync(socket, 1, all, "translatedtranslated", true);
        await FinishPreviewSessionAsync(socket, model);
        Assert.Equal([first, next], factory.Upstream.Calls.Select(c => ReadPhrase(c.Body)));
    }

    [Theory]
    [InlineData("\"Listen.\"", " A new show,", " starting tonight.")]
    [InlineData("“Are we ready?”", " Next week,", " we return.")]
    [InlineData("(Keep it safe!)", " A new guide,", " for new arrivals.")]
    [InlineData("「明白了。」", "下一站，", "请下车。")]
    [InlineData("Go!", " Breaking news,", " from the harbor.")]
    [InlineData("Wait?!", " Here are the rules,", " one at a time.")]
    [InlineData("We met Dr. Brown.", " New arrivals,", " please wait.")]
    [InlineData("The reading is 12.75.", " Next time,", " check again.")]
    [InlineData("The guide closed the museum.", " Across town,", " a parade began.")]
    [InlineData("The pilot left the terminal,", " \"Summer Rain\" starts tonight.", " Doors open soon.")]
    [InlineData("最后一班车已到站。", "今天下午，", "欢迎来参观。")]
    public async Task Standard_keeps_a_new_opening_out_of_the_previous_stable_sentence(
        string previous, string opening, string rest)
    {
        using var factory = new LiveFactory();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Light);
        using var model = factory.StandardSocket;
        using var socket = await OpenStandardAsync(factory, http, model);
        var text = previous + opening + rest;
        await DraftAsync(socket, model, previous + opening);
        await DraftAsync(socket, model, text);
        var first = await CaptionAsync(socket, 1, text, "translated", false);
        Assert.Equal(previous.Length, first.GetProperty("sourceStart").GetInt32());
        await model.SendTextAsync(RecognitionFrame(text, true));
        await CaptionAsync(socket, 1, text, "translated", false);
        await CaptionAsync(socket, 1, text, "translatedtranslated", true);
        await FinishPreviewSessionAsync(socket, model);
        Assert.Equal([previous, (opening + rest).Trim()], factory.Upstream.Calls.Select(c => ReadPhrase(c.Body)));
    }

    [Fact]
    public async Task Standard_coalesces_rapid_subclauses_without_delaying_the_final()
    {
        using var factory = new LiveFactory();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Light);
        using var model = factory.StandardSocket;
        using var socket = await OpenStandardAsync(factory, http, model);
        const string first = "Lock the gate.";
        const string second = "Walk north.";
        const string tail = "Turn left.";
        factory.Upstream.Responder = (_, body) => PhraseResponse(ReadPhrase(body) == first ? "锁好门。" : "往北走。再左转。");
        await DraftAsync(socket, model, first);
        await DraftAsync(socket, model, first + " " + second);
        await CaptionAsync(socket, 1, first + " " + second, "锁好门。", false);
        await SendSpeechSampleAsync(socket, model, 19200); // 600 ms，仍在完整句合并窗口内。
        var final = first + " " + second + " " + tail;
        await DraftAsync(socket, model, final, "锁好门。");
        await model.SendTextAsync(RecognitionFrame(final, true));
        await CaptionAsync(socket, 1, final, "锁好门。", false);
        await CaptionAsync(socket, 1, final, "锁好门。往北走。再左转。", true);
        Assert.Equal([first, second + " " + tail], factory.Upstream.Calls.Select(c => ReadPhrase(c.Body)));
    }

    [Fact]
    public async Task Standard_revision_continues_before_final_without_retranslating_the_prefix()
    {
        using var factory = new LiveFactory();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Light);
        using var model = factory.StandardSocket;
        using var socket = await OpenStandardAsync(factory, http, model);
        const string head = "Open your map.";
        const string wrong = "Take the ferry.";
        const string revised = "Take the subway.";
        const string next = "Get off downtown.";
        factory.Upstream.Responder = (_, body) => PhraseResponse(ReadPhrase(body) switch
        {
            head => "打开地图。",
            wrong => "坐船。",
            revised => "坐地铁。",
            next => "在市区下车。",
            _ => "unexpected"
        });
        await DraftAsync(socket, model, head);
        await DraftAsync(socket, model, head + " " + wrong);
        await CaptionAsync(socket, 1, head + " " + wrong, "打开地图。", false);
        await AdvanceAudioAsync(socket, model);
        var stale = head + " " + wrong + " Get";
        await DraftAsync(socket, model, stale, "打开地图。");
        await CaptionAsync(socket, 1, stale, "打开地图。坐船。", false);
        await AdvanceAudioAsync(socket, model);
        var prefix = head + " " + revised;
        await model.SendTextAsync(RecognitionFrame(prefix + " Get"));
        var all = prefix + " " + next;
        await DraftAsync(socket, model, all, "打开地图。");
        var early = await CaptionAsync(socket, 1, all, "打开地图。坐地铁。", false);
        Assert.Equal(prefix.Length, early.GetProperty("sourceStart").GetInt32());
        await model.SendTextAsync(RecognitionFrame(all, true));
        await CaptionAsync(socket, 1, all, "打开地图。坐地铁。", false);
        await CaptionAsync(socket, 1, all, "打开地图。坐地铁。在市区下车。", true);
        await FinishPreviewSessionAsync(socket, model);
        Assert.Equal([head, wrong, revised, next], factory.Upstream.Calls.Select(c => ReadPhrase(c.Body)));
    }

    [Fact]
    public async Task Standard_revision_ignores_a_single_unstable_change()
    {
        using var factory = new LiveFactory();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Light);
        using var model = factory.StandardSocket;
        using var socket = await OpenStandardAsync(factory, http, model);
        const string first = "Take the stairs.";
        await DraftAsync(socket, model, first);
        await DraftAsync(socket, model, first + " Go");
        await CaptionAsync(socket, 1, first + " Go", "translated", false);
        await model.SendTextAsync(RecognitionFrame("Take the lift. Go"));
        await DraftAsync(socket, model, first + " Go left.", "translated");
        await model.SendTextAsync(RecognitionFrame(first + " Go left.", true));
        await CaptionAsync(socket, 1, first + " Go left.", "translated", false);
        await CaptionAsync(socket, 1, first + " Go left.", "translatedtranslated", true);
        await FinishPreviewSessionAsync(socket, model);
        Assert.Equal([first, "Go left."], factory.Upstream.Calls.Select(c => ReadPhrase(c.Body)));
    }

    [Theory]
    [InlineData("North winds carry snow across the frozen valley while early trains cross several bridges before sunrise and return later", "North winds carry snow across the frozen valley")]
    [InlineData("清晨出发的列车穿过山谷缓慢前行着旅客透过车窗望见远方平静的湖面和树木", "清晨出发的列车穿过山谷缓慢前行着")]
    public async Task Standard_revision_bounds_a_long_stable_run_without_punctuation(string source, string part)
    {
        using var factory = new LiveFactory();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Light);
        using var model = factory.StandardSocket;
        using var socket = await OpenStandardAsync(factory, http, model);
        await DraftAsync(socket, model, source);
        var all = source + " today";
        await DraftAsync(socket, model, all);
        await CaptionAsync(socket, 1, all, "translated", false);
        Assert.Equal(part, ReadPhrase(Assert.Single(factory.Upstream.Calls).Body));
        await model.SendTextAsync(RecognitionFrame(all, true));
        await CaptionAsync(socket, 1, all, "translated", false);
        await CaptionAsync(socket, 1, all, "translatedtranslated", true);
        await FinishPreviewSessionAsync(socket, model);
        Assert.Equal(all[part.Length..].Trim(), ReadPhrase(factory.Upstream.Calls.Last().Body));
    }

    private static async Task FinishPreviewSessionAsync(WebSocket socket, WebSocket model)
    {
        await socket.SendTextAsync("""{"type":"stop"}""");
        await ReadStandardActionAsync(model, "finish-task");
        await model.SendTextAsync("""{"header":{"event":"task-finished"}}""");
        // 收尾时可有进度和结算回执；不能把多发的字幕当作用量跳过，也不能直接销毁测试连接。
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (true)
        {
            var text = await socket.ReceiveTextAsync().WaitAsync(deadline.Token);
            var type = JsonSerializer.Deserialize<JsonElement>(text).GetProperty("type").GetString();
            if (type == "finished") break;
            Assert.Equal("usage", type);
        }
        await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", deadline.Token);
    }

    private static async Task AdvanceAudioAsync(WebSocket socket, WebSocket model)
    {
        for (int i = 0; i < 3; i++)
            await SendSpeechSampleAsync(socket, model);
    }

    private static async Task SendSpeechSampleAsync(WebSocket socket, WebSocket model, int bytes = 32000)
    {
        await socket.SendBinaryAsync(new byte[bytes]);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var audio = await model.ReceiveAsync(new ArraySegment<byte>(new byte[32000]), deadline.Token);
        Assert.Equal(WebSocketMessageType.Binary, audio.MessageType);
    }

    private static async Task DraftAsync(WebSocket socket, WebSocket model, string text, string target = "")
    {
        await model.SendTextAsync(RecognitionFrame(text));
        await CaptionAsync(socket, 1, text, target, false);
    }

    private static string RecognitionFrame(string text, bool final = false) => JsonSerializer.Serialize(new
    {
        header = new { @event = "result-generated" },
        payload = new
        {
            output = new { sentence = new { sentence_id = 1, text, sentence_end = final } },
            usage = final ? new { duration = 8 } : null
        }
    });

    private static string ReadPhrase(string body) =>
        JsonSerializer.Deserialize<JsonElement>(body).GetProperty("messages")[0].GetProperty("content").GetString()
        ?? throw new InvalidDataException("Translation text is missing.");

    private static HttpResponseMessage PhraseResponse(string translation) =>
        StubUpstreamHandler.Json(JsonSerializer.Serialize(new { choices = new[] { new { message = new { content = translation } } } }));
}
