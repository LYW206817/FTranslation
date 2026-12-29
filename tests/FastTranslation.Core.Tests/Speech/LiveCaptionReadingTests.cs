using FastTranslation.Core.Speech;
using Xunit;

namespace FastTranslation.Core.Tests.Speech;

public sealed class LiveCaptionReadingTests
{
    private static SpeechTranscriptLine Pair(int id, string source, string target, bool final = false) =>
        new(id, source, target, final, DateTimeOffset.UnixEpoch);

    [Fact]
    public void A_stable_bilingual_pair_can_yield_to_new_speech_without_waiting_twice()
    {
        var reading = new LiveCaptionReading();
        var pair = Pair(1, "It is morning.", "天亮了。");
        reading.Present(pair, default, 100);
        var final = pair with { IsFinal = true };
        reading.Present(final, default, 1600);
        Assert.False(reading.CanYieldToDraft(final, 2099));
        Assert.True(reading.CanYieldToDraft(final, 2100));
        Assert.False(reading.CanYieldToDraft(final with { SentenceId = 2 }, 2100));
        Assert.False(reading.CanYieldToDraft(final with { Target = "清晨。" }, 2100));
        var correction = pair with { Target = "清晨。" };
        reading.Present(correction, default, 2200);
        Assert.False(reading.CanYieldToDraft(correction, 2300));
        reading.Present(correction with { Source = "Morning." }, default, 4000);
        Assert.False(reading.CanYieldToDraft(correction, 4200));
        reading.Reset();
        Assert.False(reading.CanYieldToDraft(correction, 8000));
    }

    [Theory]
    [InlineData("Please,")]
    [InlineData("please")]
    public void Short_continuations_stay_readable_without_holding_back_the_new_text(string start)
    {
        var reading = new LiveCaptionReading();
        reading.Present(Pair(1, start, "求你了，", true), default, 0);
        var next = Pair(2, "believe", "相");
        Assert.Equal((new CaptionText(start + " believe", "求你了，相"), 0), reading.Present(next, default, 600));
        var end = next with { Source = "believe me.", Target = "相信我。", IsFinal = true };
        Assert.Equal((new CaptionText(start + " believe me.", "求你了，相信我。"), 0), reading.Present(end, default, 1420));
        var different = Pair(3, "I am here.", "我在这。");
        Assert.Equal((different.MovieText(), 0), reading.Present(different, default, 1450));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Chinese_source_only_and_redundant_translation_keep_an_unfinished_phrase(bool sameId)
    {
        const string start = "像前几年那样每天都会给你制造很多";
        using var service = new SpeechTranscriptService(new(16000));
        var reading = new LiveCaptionReading();
        service.SubmitCaption(1, start, start, !sameId);
        var first = service.Snapshot().Single();
        Assert.Equal((new CaptionText("", start), 0), reading.Present(first, default, 0));
        var cue = sameId ? new CaptionStart(start.Length, start.Length) : default;
        var text = (sameId ? start : "") + "惊喜";
        service.SubmitCaption(sameId ? 1 : 2, text, sameId ? start : "", false, cue);
        var expected = new CaptionText("", start + "惊喜");
        Assert.Equal((expected, 0), reading.Present(service.Snapshot().Last(), default, 370));
        service.SubmitCaption(sameId ? 1 : 2, text, text + "。", true, cue);
        Assert.Equal((expected, 0), reading.Present(service.Snapshot().Last(), default, 450));
        Assert.Equal(text, service.Snapshot().Last().Source);
    }

    [Theory]
    [InlineData(2, true, 250)]
    [InlineData(4, false, 250)]
    [InlineData(2, false, 3100)]
    public void Continuation_context_never_crosses_a_gap_number_skip_or_long_pause(int id, bool gap, int time)
    {
        var reading = new LiveCaptionReading();
        reading.Present(Pair(1, "Please,", "求你了，", true), default, 0);
        var next = Pair(id, "believe me.", "相信我。") with { IsAfterGap = gap };
        Assert.Equal((next.MovieText(), 0), reading.Present(next, default, time));
    }

    [Fact]
    public void A_visible_source_completed_in_the_same_frame_as_the_next_unit_keeps_its_translation()
    {
        using var service = new SpeechTranscriptService(new(16000));
        service.SubmitCaption(1, "Old. We", "旧。", false, new(5, 2));
        var draft = service.Snapshot().Single();
        service.SubmitCaption(1, "Old. We left. ", "旧。我们走了。", false, draft.Cue);
        service.SubmitCaption(1, "Old. We left. At", "旧。我们走了。那", false, new(14, 7));
        var next = service.Snapshot().Single();
        var reading = new LiveCaptionReading();
        var combined = reading.Present(next, default, 0, visibleDraft: draft);
        Assert.Equal((new CaptionText("We left. At", "我们走了。那"), 0), combined);
        var final = next with { Source = next.Source + " noon.", Target = next.Target + "是中午。", IsFinal = true };
        Assert.Equal("我们走了。那是中午。", reading.Present(final, default, 15).Text.Primary);
        Assert.Equal(new CaptionText("At", "那"), next.MovieText());
        Assert.Equal(new CaptionText(next.Source, next.Target), next.HistoryText().Single());
        Assert.Equal(next.MovieText(next.Cue), reading.Present(next, next.Cue, 32).Text);
    }

    [Theory]
    [InlineData("We", "We left. ", "走了。", true)]
    [InlineData("We", "They left. ", "走了。", false)]
    [InlineData("We", "We left.\n", "走了。", false)]
    [InlineData("We", "We left. ", "走了。\n", false)]
    [InlineData("We", "We left. ", " 一二三四五六七八九十一二三四五六七八九十一二三四 ", true)]
    [InlineData("We", "We left. ", "一二三四五六七八九十一二三四五六七八九十一二三四五", false)]
    [InlineData("我", "我走了。", "我走了。", false)]
    public void Only_the_adjacent_intact_bilingual_unit_can_complete_a_visible_draft(
        string first, string source, string target, bool join)
    {
        using var service = new SpeechTranscriptService(new(16000));
        service.SubmitCaption(2, first, "", false);
        var draft = service.Snapshot().Single();
        var cue = new CaptionStart(source.Length, target.Length);
        service.SubmitCaption(2, source + "Next.", target + "继续。", true, cue);
        var line = service.Snapshot().Single();
        var expected = join ? new CaptionText(line.Source, line.Target) : line.MovieText();
        Assert.Equal((expected, 0), new LiveCaptionReading().Present(line, default, 0, visibleDraft: draft));
        foreach (var other in new[] { draft with { SentenceId = 1 }, draft with { IsAfterGap = true } })
            Assert.Equal(line.MovieText(), new LiveCaptionReading().Present(line, default, 0, visibleDraft: other).Text);
        Assert.Equal(line.MovieText(), new LiveCaptionReading().Present(line, cue, 0, visibleDraft: draft).Text);
    }

    [Fact]
    public void Only_the_actual_gap_stops_rejoining_later_units_in_the_same_speech()
    {
        using var service = new SpeechTranscriptService(new(16000));
        service.SubmitCaption(1, "Hello.\nWe", "你好。\n", false, new(7, 4), afterGap: true);
        var draft = service.Snapshot().Single();
        service.SubmitCaption(1, "Hello.\nWe left. At noon.", "你好。\n我们走了。中午。", true, new(16, 9), afterGap: true);
        var line = service.Snapshot().Single();
        var reading = new LiveCaptionReading();
        Assert.Equal(new CaptionText("We left. At noon.", "我们走了。中午。"),
            reading.Present(line, default, 100, visibleDraft: draft).Text);
    }

    [Theory]
    [InlineData("At", "")]
    [InlineData("", "那")]
    public void A_single_sided_next_unit_cannot_skip_the_completed_pair(string source, string target)
    {
        using var service = new SpeechTranscriptService(new(16000));
        service.SubmitCaption(3, "We", "", false);
        var draft = service.Snapshot().Single();
        service.SubmitCaption(3, "We left. " + source, "我们走了。" + target, false, new(9, 5));
        var next = service.Snapshot().Single();
        var reading = new LiveCaptionReading();
        Assert.Equal((new CaptionText("We left. ", "我们走了。" + target), 0),
            reading.Present(next, default, 500, visibleDraft: draft));
        service.SubmitCaption(3, "We left. At noon.", "我们走了。那是中午。", true, next.Cue);
        var final = service.Snapshot().Single();
        Assert.Equal((new CaptionText(final.Source, final.Target), 0), reading.Present(final, default, 620));
        Assert.Equal("那是中午。", reading.Present(final, final.Cue, 625).Text.Primary);
    }

    [Fact]
    public void A_whitespace_only_translation_delta_does_not_restore_the_previous_pair()
    {
        var reading = new LiveCaptionReading();
        var previous = Pair(1, "Hello.", "你好。");
        reading.Present(previous, default, 0);
        var next = Pair(1, "Hello. Next", "你好。 ") with { Cue = new(6, 3) };
        Assert.True(reading.CanYieldToDraft(next, 2100));
        Assert.True(reading.CanYieldToDraft(next with { Target = "你好。 \t" }, 2110));
        Assert.False(reading.CanYieldToDraft(next with { Target = "你好。 下" }, 2120));
    }

    [Theory]
    [InlineData("They are carrying ", "他们拿着", "If you understand the question, answer.", "行李。如果听懂了问题，请回答。", true)]
    [InlineData("They are carrying ", "他们拿着", "Hi! I have a question.", "你好！我有个问题。", false)]
    [InlineData("They are carrying ", "他们拿着", "No. We have a question.", "不。我们有个问题。", false)]
    [InlineData("They left. ", "他们走了。", "If you understand the question, answer.", "好。如果听懂了问题，请回答。", false)]
    [InlineData("They are carrying ", "他们拿着", "If you understand the question, answer.", "3。如果听懂了问题，请回答。", false)]
    [InlineData("He is waiting ", "他等着", "I do not agree. Try again.", "不同意。再试一次。", false)]
    [InlineData("I'm listening ", "我听着", "We can do this. Let's go.", "能行。出发吧。", false)]
    [InlineData("I'm listening ", "我听着", "I know we can do it！ Let's go.", "能行。出发吧。", false)]
    public void A_short_late_completion_stays_in_history_and_never_rewrites_the_raw_snapshot(
        string previous, string translation, string next, string current, bool move)
    {
        using var service = new SpeechTranscriptService(new(16000));
        var history = new SpeechHistorySession(SpeechMode.Live, "zh");
        history.BeginPart(service);
        var source = previous + "\n" + next;
        var target = translation + "\n" + current;
        var cue = new CaptionStart(previous.Length + 1, translation.Length + 1);
        service.SubmitCaption(2, previous, translation, false, afterGap: true);
        service.SubmitCaption(2, source, target, false, cue, afterGap: true);
        service.SubmitCaption(2, source, target, true, cue, afterGap: true);
        var line = Assert.Single(service.Snapshot());
        var expected = move ? current[3..] : current;
        Assert.Equal(new CaptionText(next, expected), line.MovieText());
        Assert.Equal(expected, new LiveCaptionReading().Present(line, default, 0).Text.Primary);
        Assert.Equal(move ? translation + "行李。\n" + expected : target, line.HistoryText().Single().Primary);
        Assert.Equal(target, line.Target);
        Assert.Equal(cue, line.Cue);
        Assert.Equal(current, line.HistoryText(cue).Single().Primary);
        Assert.Equal(current, line.MovieText(cue).Primary);
        Assert.Equal(current, new LiveCaptionReading().Present(line, cue, 0).Text.Primary);
        history.StopClock();
        Assert.Equal(target, Assert.Single(Assert.IsType<SpeechRecord>(history.Complete()).Lines).Target);
    }

    [Fact]
    public void A_final_alone_does_not_guess_a_boundary_and_a_third_source_does_not_restore_a_shifted_tail()
    {
        using var service = new SpeechTranscriptService(new(16000));
        const string first = "They are carrying \n";
        const string second = "If you hear my voice, answer. ";
        const string start = "他们拿着\n";
        const string rest = "背包。如果听到我的声音，请回答。";
        var cue = new CaptionStart(first.Length, start.Length);
        service.SubmitCaption(1, first + second, start + rest, true, cue, afterGap: true);
        Assert.Equal(rest, Assert.Single(service.Snapshot()).MovieText().Primary);
        service.SubmitCaption(2, first + second, start + rest, false, cue, afterGap: true);
        Assert.Equal(rest[3..], service.Snapshot()[1].MovieText().Primary);
        var next = new CaptionStart(first.Length + second.Length, start.Length + rest.Length);
        service.SubmitCaption(2, first + second + "Next", start + rest, false, next, afterGap: true);
        var line = service.Snapshot()[1];
        Assert.Equal(rest[3..], line.MovieText().Primary);
        Assert.Equal(rest, line.MovieText(cue).Primary);
        service.SubmitCaption(2, first + second + "Next", start + rest + "下一个", true, next, afterGap: true);
        Assert.Equal("下一个", service.Snapshot()[1].MovieText().Primary);
    }

    [Fact]
    public void Uncertain_tail_never_flashes_alone_or_waits_for_more_than_two_frames()
    {
        using var service = new SpeechTranscriptService(new(16000));
        const string prior = "They are carrying ";
        const string next = "If you hear my voice";
        const string target = "他们拿着";
        var cue = new CaptionStart(prior.Length + 1, target.Length + 1);
        service.SubmitCaption(1, prior, target, false, afterGap: true);
        service.SubmitCaption(1, prior + "\n" + next, target + "\n行李", false, cue, afterGap: true);
        var line = Assert.Single(service.Snapshot());
        var reading = new LiveCaptionReading();
        Assert.Equal((new CaptionText(next, ""), 32), reading.Present(line with { Target = line.Target[..^1] }, default, 1000));
        Assert.Equal((new CaptionText(next, ""), 25), reading.Present(line, default, 1007));
        var fragment = line with { Target = line.Target + "。" };
        Assert.Equal(18, reading.Present(fragment, default, 1014).WaitMs);
        Assert.Equal((new CaptionText(next, "如果"), 0),
            reading.Present(fragment with { Target = fragment.Target + "如果" }, default, 1017));
        reading.Reset();
        reading.Present(line, default, 1500);
        Assert.Equal((line.MovieText(), 0), reading.Present(line, default, 1532));
        Assert.Equal(0, reading.Present(fragment, default, 1535).WaitMs);
        reading.Reset();
        Assert.Equal(0, reading.Present(fragment with { IsFinal = true }, default, 2000).WaitMs);
        Assert.Equal(0, reading.Present(line, cue, 2001).WaitMs);
    }

    [Fact]
    public void A_longer_source_never_blanks_a_translation_that_is_already_visible()
    {
        using var service = new SpeechTranscriptService(new(16000));
        const string first = "They are carrying \n";
        const string target = "他们拿着\n";
        service.SubmitCaption(1, first + "If you hear", target + "行", false,
            new(first.Length, target.Length), afterGap: true);
        var line = Assert.Single(service.Snapshot());
        var reading = new LiveCaptionReading();
        Assert.Equal("行", reading.Present(line, default, 1000).Text.Primary);
        var more = line with { Source = line.Source + " my voice" };
        Assert.Equal((new CaptionText("If you hear my voice", "行"), 0), reading.Present(more, default, 1007));
        reading.Reset();
        Assert.Equal((more.MovieText(), 0), reading.Present(more, default, 1020, targetAlreadyVisible: true));
        Assert.Equal((more.MovieText(), 0), reading.Present(more, default, 1022));
    }

    [Theory]
    [InlineData("Our friends", "朋友们")]
    [InlineData("Our friends", "")]
    [InlineData("", "朋友们")]
    public void A_gap_draft_stays_visible_until_there_is_a_replacement(string source, string target)
    {
        var reading = new LiveCaptionReading();
        reading.Present(Pair(1, "Sunrise.", "日出了。", true), default, 0);
        var tail = Pair(3, source, target) with { IsAfterGap = true };
        foreach (var at in new long[] { 50, 1550, 9000 })
            Assert.Equal((tail.MovieText(), 0), reading.Present(tail, default, at));
        var next = Pair(4, "Hello", "你好");
        Assert.Equal((next.MovieText(), 0), reading.Present(next, default, 9100));
    }

    [Fact]
    public void A_new_unit_after_a_line_break_never_restores_the_previous_prefix()
    {
        var reading = new LiveCaptionReading();
        var tail = Pair(2, "The sea", "海洋") with { IsAfterGap = true };
        reading.Present(tail, default, 1400);
        var next = tail with { Source = "The sea\nLook!", Target = "海洋\n看！", Cue = new(8, 3) };
        Assert.Equal((new CaptionText("Look!", "看！"), 0), reading.Present(next, default, 1600));
    }

    [Theory]
    [InlineData(SpeechMode.Live, true, true)]
    [InlineData(SpeechMode.Live, false, false)]
    [InlineData(SpeechMode.Standard, true, false)]
    public void Only_live_captions_accept_the_optional_break(SpeechMode mode, bool hint, bool expected)
    {
        using var service = new SpeechTranscriptService(new(16000, Mode: mode));
        SpeechTranscriptLine? shown = null;
        service.LineUpdated += line => shown = line;
        service.SubmitCaption(1, "Test", "测试", false, afterGap: hint);
        Assert.NotNull(shown);
        Assert.Equal(expected, shown.IsAfterGap);
        Assert.Equal(new CaptionText("Test", "测试"), shown.HistoryText().Single());
    }

    [Fact]
    public void Adjacent_units_are_visible_together_without_delaying_new_text()
    {
        var reading = new LiveCaptionReading();
        var first = Pair(1, "Blue. ", "蓝色。");
        var second = Pair(1, "Blue. Green.", "蓝色。绿") with { Cue = new(6, 3) };
        reading.Present(first, default, 0);
        var (joined, delay) = reading.Present(second, default, 313);
        Assert.Equal(0, delay);
        Assert.Equal(new CaptionText(second.Source, second.Target), joined);
        var complete = second with { Target = "蓝色。绿色。" };
        Assert.Equal(complete.Target, reading.Present(complete, default, 450).Text.Primary);
        var third = Pair(1, "Blue. Green. Red.", "蓝色。绿色。红色。") with { Cue = new(12, 6) };
        Assert.Equal("绿色。红色。", reading.Present(third, default, 600).Text.Primary);
        Assert.Equal("红色。", third.MovieText().Primary);
        Assert.Equal("蓝色。绿色。红色。", third.HistoryText().Single().Primary);
    }

    [Theory]
    [InlineData(130)]
    [InlineData(2100)]
    public void Separated_units_never_join_in_movie_or_lose_the_tail_in_history(int at)
    {
        var reading = new LiveCaptionReading();
        var old = Pair(2, "At the gate ", "门口");
        reading.Present(old, default, 0);
        var next = Pair(2, "At the gate \nListen!", "门口\n听！") with
        {
            Cue = new(old.Source.Length + 1, old.Target.Length + 1)
        };
        var (text, delay) = reading.Present(next, default, at);
        Assert.Equal(0, delay);
        Assert.Equal(new CaptionText("Listen!", "听！"), text);
        Assert.Equal(new CaptionText(next.Source, next.Target), next.HistoryText().Single());
    }

    [Theory]
    [InlineData("One. Two.", "一。二。", 0, 1600)]
    [InlineData("One. Two.", "一。二。", 2, 320)]
    [InlineData("Six. Two.", "一。二。", 0, 320)]
    [InlineData("One. Two.", "壹。二。", 0, 320)]
    public void Never_replay_expired_cleared_or_rewritten_prefix(string source, string target, int cut, int at)
    {
        var reading = new LiveCaptionReading();
        reading.Present(Pair(1, "One. ", "一。"), default, 0);
        var next = Pair(1, source, target) with { Cue = new(5, 2) };
        Assert.Equal(new CaptionText("Two.", "二。"), reading.Present(next, new(0, cut), at).Text);
    }

    [Fact]
    public void Different_sentences_never_mix_or_wait_for_the_old_reading_deadline()
    {
        var reading = new LiveCaptionReading();
        var first = Pair(1, "Keep the whole sentence.", "让正在阅读的人能够看到这一句话的完整内容。", true);
        reading.Present(first, default, 0);
        var next = Pair(2, "Next.", "下");
        Assert.Equal((next.MovieText(), 0), reading.Present(next, default, 596));
        var final = next with { Target = "下一幕。", IsFinal = true };
        Assert.Equal((final.MovieText(), 0), reading.Present(final, default, 1200));
        Assert.Equal((new CaptionText("Next.", "下一幕。"), 0), reading.Present(final, default, 1246));
    }

    [Fact]
    public void A_burst_never_queues_captions_and_reset_drops_the_prefix()
    {
        var reading = new LiveCaptionReading();
        var first = Pair(1, "First.", "第一句。", true);
        var second = Pair(2, "Next.", "第二句。", true);
        var third = Pair(3, "Last.", "第三句。", true);
        reading.Present(first, default, 0);
        Assert.Equal((second.MovieText(), 0), reading.Present(second, default, 900));
        Assert.Equal((third.MovieText(), 0), reading.Present(third, default, 950));
        Assert.Equal((first.MovieText(), 0), reading.Present(first with { SentenceId = 4 }, default, 1000));
        reading.Reset();
        Assert.Equal((second.MovieText(), 0), reading.Present(second, default, 1100));
    }

    [Fact]
    public void Long_lines_neither_block_nor_get_prepended_to_the_next_fragment()
    {
        var reading = new LiveCaptionReading();
        var first = Pair(1, "First. ", new string('字', 25), true);
        reading.Present(first, default, 0);
        Assert.Equal(0, reading.Present(Pair(2, "Second.", "下一句。"), default, 622).WaitMs);
        reading.Reset();
        reading.Present(first with { IsFinal = false }, default, 0);
        var next = Pair(1, first.Source + "Next.", first.Target + "继续。") with { Cue = new(7, 25) };
        Assert.Equal((new CaptionText("Next.", "继续。"), 0), reading.Present(next, default, 622));
    }
}
