using FastTranslation.Core.Speech;
using Xunit;

namespace FastTranslation.Core.Tests.Speech;

public sealed class SpeechCaptionDisplayTests
{
    private static SpeechTranscriptService Live(string language = "zh") =>
        new(new SpeechSessionOptions(16000, LiveTargetLanguage: language));

    [Theory]
    [InlineData(SpeechMode.Standard, true, true, true)]
    [InlineData(SpeechMode.Standard, true, false, false)]
    [InlineData(SpeechMode.Standard, false, true, false)]
    [InlineData(SpeechMode.Live, true, true, false)]
    public void Only_a_late_standard_recovery_is_restricted_to_history(SpeechMode mode, bool recovered,
        bool newer, bool historyOnly)
    {
        using var service = new SpeechTranscriptService(new SpeechSessionOptions(16000, Mode: mode));
        service.SubmitCaption(1, "The gate.", "", false);
        if (newer) service.SubmitCaption(2, "A new day", "", false);
        service.SubmitCaption(1, "The gate.", "大门。", true, recovered: recovered);
        service.SubmitCaption(1, "The gate.", "重放。", true, recovered: true);
        var line = service.Snapshot()[0];
        Assert.Equal(historyOnly, line.IsHistoryOnly);
        Assert.Equal("大门。", Assert.Single(line.HistoryText()).Primary);
    }

    [Fact]
    public void Standard_recovery_cannot_revive_an_evicted_caption()
    {
        using var service = new SpeechTranscriptService(new SpeechSessionOptions(16000, 1, Mode: SpeechMode.Standard));
        service.SubmitCaption(1, "The gate.", "", false);
        service.SubmitCaption(2, "Another day.", "另一天。", true);
        service.SubmitCaption(1, "The gate.", "大门。", true, recovered: true);
        Assert.Equal(2, Assert.Single(service.Snapshot()).SentenceId);
    }

    [Theory]
    [InlineData("And that was all. ", true)]
    [InlineData("“Go!”", true)]
    [InlineData("「到了。」", true)]
    [InlineData("Wait?!", true)]
    [InlineData("In the garden,", false)]
    [InlineData("We saw Dr.", false)]
    [InlineData("From the U.S.", false)]
    [InlineData("It cost 12.75", false)]
    public void Standard_checks_the_translated_source_for_a_sentence_end(string source, bool complete)
    {
        using var service = new SpeechTranscriptService(new SpeechSessionOptions(16000, Mode: SpeechMode.Standard));
        const string target = "已译。";
        var end = new CaptionStart(source.Length, target.Length);
        service.SubmitCaption(1, source + " More words.", target, false, end);
        Assert.Equal(complete, Assert.Single(service.Snapshot()).EndsStandardSentence);
        service.SubmitCaption(1, source, target, true, default);
        Assert.Equal(complete, Assert.Single(service.Snapshot()).EndsStandardSentence);
    }

    [Theory]
    [InlineData("嗯")]
    [InlineData(" 对。")]
    public void Standard_does_not_replace_a_confirmed_pair_with_one_tentative_han_character(string noise)
    {
        using var service = new SpeechTranscriptService(new SpeechSessionOptions(16000, Mode: SpeechMode.Standard));
        const string source = "Sign the form.", target = "签字。";
        var cue = new CaptionStart(source.Length, target.Length);
        service.SubmitCaption(1, source + noise, target, false, cue);
        var line = Assert.Single(service.Snapshot());
        Assert.Equal(new CaptionText(source, target), line.MovieText());
        Assert.Equal(noise, line.HistoryText().Last().Primary);
        Assert.Equal(new CaptionText("", ""), line.MovieText(cue));
        service.SubmitCaption(1, source + noise, target + "对。", true, cue);
        Assert.Equal(new CaptionText("", noise), Assert.Single(service.Snapshot()).MovieText());
    }

    [Fact]
    public void A_real_short_answer_survives_confirmation_and_live_captions_are_not_filtered()
    {
        using var service = new SpeechTranscriptService(new SpeechSessionOptions(16000, Mode: SpeechMode.Standard));
        using var live = Live();
        service.SubmitCaption(1, "对", "", false);
        live.SubmitCaption(1, "对", "", false);
        Assert.Equal(new CaptionText("", ""), Assert.Single(service.Snapshot()).MovieText());
        Assert.Equal(new CaptionText("", "对"), Assert.Single(live.Snapshot()).MovieText());
        service.SubmitCaption(1, "对", "", true);
        Assert.Equal(new CaptionText("", "对"), Assert.Single(service.Snapshot()).MovieText());
        service.SubmitCaption(2, "对面", "", false);
        Assert.Equal(new CaptionText("", "对面"), service.Snapshot().Last().MovieText());
        service.SubmitCaption(3, "Right.", "对", false);
        Assert.Equal(new CaptionText("Right.", "对"), service.Snapshot().Last().MovieText());
    }

    [Fact]
    public void Standard_revising_unconfirmed_words_does_not_replay_an_earlier_page()
    {
        using var service = new SpeechTranscriptService(new SpeechSessionOptions(16000, Mode: SpeechMode.Standard));
        const string a = "Check the cabinet.", b = "检查柜子。", c = " Take the brush.", d = "取出刷子。";
        const string next = " Carry it outside.";
        service.SubmitCaption(7, a + " Take the bus", b, false, new(a.Length, b.Length));
        service.SubmitCaption(7, a + c + next, b + d, false, new(a.Length + c.Length, b.Length + d.Length));
        var line = Assert.Single(service.Snapshot());
        Assert.Equal(new CaptionText(c, d), line.MovieText());
        Assert.Equal(new CaptionText(a + c + next, b + d), Assert.Single(line.HistoryText()));
        Assert.Equal(new CaptionText(next, ""), line.MovieText(line.Cue));
    }

    [Theory]
    [InlineData(SpeechMode.Standard)]
    [InlineData(SpeechMode.Live)]
    public void A_missing_final_unit_does_not_replay_the_previous_translation(SpeechMode mode)
    {
        using var service = new SpeechTranscriptService(new SpeechSessionOptions(16000, Mode: mode));
        const string first = "Clear the table.", translated = "清理桌面。", tail = " Stack the cups.";
        var boundary = new CaptionStart(first.Length, translated.Length);
        service.SubmitCaption(1, first + tail, translated, false, boundary);
        Assert.Equal(new CaptionText(first, translated), Assert.Single(service.Snapshot()).MovieText());

        service.SubmitCaption(1, first + tail, translated, true, boundary);
        var line = Assert.Single(service.Snapshot());
        Assert.True(line.IsUntranslated);
        Assert.Equal(new CaptionText(tail, ""), line.MovieText());
        Assert.Equal(first + tail, line.Source);
        Assert.Equal(translated, line.Target);
    }

    [Fact]
    public void A_burst_posts_once_per_sentence_without_hiding_the_first_source_or_a_late_final()
    {
        using var service = Live();
        var queue = new Queue<Action>();
        var visible = new List<SpeechTranscriptLine>();
        var observed = new List<SpeechTranscriptLine>();
        service.LineUpdated += observed.Add;
        service.LineUpdated += service.CreateLiveDisplayHandler(queue.Enqueue, visible.Add);

        service.SubmitCaption(1, "A", "", false);
        Assert.Single(queue);
        queue.Dequeue()();
        Assert.Equal("A", Assert.Single(visible).Source);

        for (int n = 1; n <= 32; n++)
            service.SubmitCaption(1, "A" + new string('b', n), "乙", false);
        service.SubmitCaption(2, "Next", "", false);
        service.SubmitCaption(1, "Above.", "上方。", true);
        service.SubmitCaption(2, "Next stop.", "下一站。", true);
        Assert.Equal(2, queue.Count);
        while (queue.TryDequeue(out var show)) show();

        Assert.Equal(36, observed.Count);
        Assert.Equal(["", "上方。", "下一站。"], visible.Select(line => line.Target));
        Assert.All(visible.Skip(1), line => Assert.True(line.IsFinal));
    }

    [Fact]
    public void A_new_cue_during_display_posts_immediately_and_keeps_its_own_text_pair()
    {
        using var service = Live();
        var queue = new Queue<Action>();
        var shown = new List<SpeechTranscriptLine>();
        service.LineUpdated += service.CreateLiveDisplayHandler(queue.Enqueue, line =>
        {
            shown.Add(line);
            if (shown.Count == 1)
                service.SubmitCaption(1, "One.Two", "一。", false, new(4, 2));
        });
        service.SubmitCaption(1, "One.", "一。", false);
        queue.Dequeue()();
        Assert.Single(queue);
        queue.Dequeue()();
        Assert.Equal("Two", shown[^1].CurrentSource);
        Assert.Empty(shown[^1].CurrentTarget);
        service.SubmitCaption(1, "One.Two", "一。二", true, new(4, 2));
        queue.Dequeue()();
        Assert.Equal("二", shown[^1].CurrentTarget);
        Assert.Empty(queue);
    }

    [Fact]
    public void Movie_holds_the_previous_pair_until_the_next_translation_has_visible_text()
    {
        using var service = Live();
        const string a = "Gate five. ", b = "五号门。", c = "Take the stairs. ", d = "走楼梯。", e = "Go left.";
        service.SubmitCaption(1, a, b, false);
        service.SubmitCaption(1, a + c, b + d, false, new(a.Length, b.Length));

        var next = new CaptionStart(a.Length + c.Length, b.Length + d.Length);
        service.SubmitCaption(1, a + c + e, b + d + " ", false, next);
        var waiting = Assert.Single(service.Snapshot());
        Assert.Equal(new CaptionText(c, d), waiting.MovieText());
        Assert.Equal(e, waiting.CurrentSource);
        Assert.Equal(" ", waiting.CurrentTarget);
        Assert.Equal(new CaptionText(a + c + e, b + d + " "), Assert.Single(waiting.HistoryText()));
        Assert.Equal(new CaptionText(e, " "), waiting.MovieText(next));

        service.SubmitCaption(1, a + c + e, b + d + "左转", false, next);
        Assert.Equal(new CaptionText(e, "左转"), Assert.Single(service.Snapshot()).MovieText());
    }

    [Fact]
    public void Movie_shows_native_source_without_waiting_for_a_duplicate_translation()
    {
        using var service = Live();
        const string source = "Turn left. ", target = "向左转。", native = "到了就告诉我。";
        service.SubmitCaption(1, source, target, false);
        service.SubmitCaption(1, source + native, target, false, new(source.Length, target.Length));

        Assert.Equal(new CaptionText("", native), Assert.Single(service.Snapshot()).MovieText());
    }

    [Fact]
    public void Queued_live_work_cannot_restore_evicted_or_disposed_captions()
    {
        using var service = new SpeechTranscriptService(new SpeechSessionOptions(16000, MaxSentences: 1));
        var queue = new Queue<Action>();
        var shown = new List<SpeechTranscriptLine>();
        service.LineUpdated += service.CreateLiveDisplayHandler(queue.Enqueue, shown.Add);
        service.SubmitCaption(1, "Morning", "早晨", true);
        service.SubmitCaption(2, "Afternoon", "下午", true);
        queue.Dequeue()();
        Assert.Empty(shown);
        service.Dispose();
        queue.Dequeue()();
        Assert.Empty(shown);
    }

    [Fact]
    public void Native_drafts_keep_the_original_in_the_primary_row_even_when_the_model_paraphrases()
    {
        using var service = Live();
        var updates = new List<SpeechTranscriptLine>();
        service.LineUpdated += updates.Add;
        const string source = "请把灯打开吧";
        service.SubmitCaption(1, source, "", false);
        service.SubmitCaption(1, source, "请开", false);
        service.SubmitCaption(1, source, "请开灯。", true);

        Assert.Equal(3, updates.Count);
        Assert.All(updates, update =>
        {
            Assert.Equal(new CaptionText("", source), update.MovieText());
            Assert.Equal(update.MovieText(), Assert.Single(update.HistoryText()));
        });
        Assert.Equal("请开灯。", Assert.Single(service.Snapshot()).Target);
    }

    [Theory]
    [InlineData("en", "We are on the way.", "We’re coming.")]
    [InlineData("ja", "もうすぐ着きます。", "まもなく到着です。")]
    [InlineData("ko", "잠깐 기다려 주세요", "잠시만요.")]
    [InlineData("fr", "Il y a une voiture.", "Une automobile est là.")]
    [InlineData("nb", "God kveld", "God kveld!")]
    [InlineData("ar", "أهلا وسهلا", "أهلا، وسهلا!")]
    [InlineData("he", "אני צריך מים", "תביא לי מים בבקשה")]
    [InlineData("el", "Ο ήλιος λάμπει", "Έχει λιακάδα")]
    [InlineData("zh", "我们还在等で列车到站。", "我们正在等车。")]
    [InlineData("zh", "请给我带の雨衣", "麻烦带上雨衣。")]
    public void Native_cues_show_one_primary_text_across_target_languages(string language, string source, string target)
    {
        using var service = Live(language);
        service.SubmitCaption(5, source, target, true);
        var line = Assert.Single(service.Snapshot());
        Assert.Equal(new CaptionText("", source), line.MovieText());
        Assert.Equal(line.MovieText(), Assert.Single(line.HistoryText()));
    }

    [Theory]
    [InlineData("zh", "来週は会議です。", "下周开会。")]
    [InlineData("zh", "美術館の特別展示", "美术馆特展")]
    [InlineData("zh", "京都駅で集合", "京都站集合")]
    [InlineData("zh", "请给我介绍すし", "请介绍一下寿司。")]
    [InlineData("zh", "我们知道这是A", "我们知道这是甲。")]
    [InlineData("zh", "学校の开放时间", "学校的开放时间")]
    [InlineData("zh", "请打开 the second tab", "请打开第二个标签页。")]
    [InlineData("ja", "周四开会", "木曜日の会議")]
    [InlineData("en", "Merci beaucoup.", "Many thanks.")]
    [InlineData("de", "Graag gedaan.", "Gern geschehen.")]
    [InlineData("ru", "Дуже добре", "Очень хорошо")]
    [InlineData("zh", "Bus 86", "公交 86 路")]
    [InlineData("zh", "1.20", "120")]
    [InlineData("en", "2-3", "23")]
    public void Foreign_or_uncertain_cues_retain_both_texts(string language, string source, string target)
    {
        using var service = Live(language);
        service.SubmitCaption(1, source, target, true);
        var line = Assert.Single(service.Snapshot());
        Assert.Equal(new CaptionText(source, target), line.MovieText());
        Assert.Equal(line.MovieText(), Assert.Single(line.HistoryText()));
    }

    [Fact]
    public void A_mixed_utterance_preserves_bilingual_middle_and_native_ends_without_extra_rows()
    {
        using var service = Live();
        const string a = "出发了。", b = "走吧。", c = "駅に着きました。", d = "已到站。";
        const string e = "下车！", f = "请下车。";
        var middle = new CaptionStart(a.Length, b.Length);
        var tail = new CaptionStart(a.Length + c.Length, b.Length + d.Length);
        service.SubmitCaption(1, a, b, false);
        service.SubmitCaption(1, a, b + d, false, middle);
        Assert.Equal(new CaptionText("", d), Assert.Single(service.Snapshot()).MovieText());
        service.SubmitCaption(1, a + c, b + d, false, middle);
        service.SubmitCaption(1, a + c + e, b + d + f, true, tail);
        var line = Assert.Single(service.Snapshot());
        Assert.Equal([new CaptionText("", a), new CaptionText(c, d), new CaptionText("", e)], line.HistoryText());
        Assert.Equal(new CaptionText("", e), line.MovieText());
        Assert.Equal(line.MovieText(), Assert.Single(line.HistoryText(tail)));
        Assert.Equal(a + c + e, line.Source);
        Assert.Equal(b + d + f, line.Target);
    }

    [Fact]
    public void A_corrected_prefix_reanchors_known_language_changes_when_the_suffix_matches()
    {
        using var service = Live();
        const string a = "伞呢", b = "雨伞呢？", c = "Here.", d = "在这。", e = "谢谢", f = "多谢。";
        const string fixedA = "伞呢？";
        service.SubmitCaption(1, a, b, false);
        service.SubmitCaption(1, a + c, b + d, false, new(a.Length, b.Length));
        service.SubmitCaption(1, a + c + e, b + d + f, false, new(a.Length + c.Length, b.Length + d.Length));
        service.SubmitCaption(1, fixedA + c + e, b + d + f, true, new(fixedA.Length + c.Length, b.Length + d.Length));
        var line = Assert.Single(service.Snapshot());
        Assert.Equal([new CaptionText("", fixedA), new CaptionText(c, d), new CaptionText("", e)], line.HistoryText());
    }

    [Fact]
    public void A_revised_first_fragment_does_not_leave_a_spurious_language_boundary()
    {
        using var service = Live();
        const string a = "Check", b = "查看", c = "。这里。", d = "。这边。";
        const string corrected = "Check 设置", translated = "查看设置";
        service.SubmitCaption(1, a + c, b + d, false, new(a.Length, b.Length));
        service.SubmitCaption(1, corrected + c, translated + d, true, new(corrected.Length, translated.Length));
        var line = Assert.Single(service.Snapshot());
        Assert.Equal([new CaptionText(corrected, translated), new CaptionText("", c)], line.HistoryText());
    }

    [Fact]
    public void Adjacent_cues_still_form_one_selectable_history_segment()
    {
        using var service = Live();
        service.SubmitCaption(1, "晚点", "稍后", false);
        service.SubmitCaption(1, "晚点见。", "稍后再会。", true, new(2, 2));
        var line = Assert.Single(service.Snapshot());
        Assert.Equal(new CaptionText("", "晚点见。"), Assert.Single(line.HistoryText()));
        Assert.Equal(new CaptionText("", "见。"), line.MovieText());
    }
}
