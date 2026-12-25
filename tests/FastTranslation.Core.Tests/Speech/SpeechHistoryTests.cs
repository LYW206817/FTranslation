using System.Text.Json;
using FastTranslation.Core.Speech;
using Xunit;

namespace FastTranslation.Core.Tests.Speech;

public sealed class SpeechHistoryTests
{
    private readonly TestClock _clock = new();

    [Fact]
    public void Original_single_language_flag_survives_record_round_trip()
    {
        const string json = """{"Offset":"00:00:02","Source":"同语种","Target":"同语种","Single":true}""";
        var line = Assert.IsType<SpeechHistoryLine>(JsonSerializer.Deserialize<SpeechHistoryLine>(json));
        Assert.True(line.IsSingleLanguage);
        Assert.True(JsonSerializer.SerializeToElement(line).GetProperty("Single").GetBoolean());
    }

    [Theory]
    [InlineData(SpeechMode.Standard)]
    [InlineData(SpeechMode.Live)]
    public void Final_after_display_eviction_updates_only_history(SpeechMode mode)
    {
        using var text = new SpeechTranscriptService(new(16000, 100, Mode: mode), _clock);
        var history = new SpeechHistorySession(mode, "zh", _clock);
        history.BeginPart(text);
        text.SubmitCaption(1, "Old draft", "", false);
        _clock.Advance(2);
        for (var id = 2; id <= 101; id++) text.SubmitCaption(id, "Next", "下一句", true);
        var display = text.Snapshot();
        var events = 0;
        text.LineUpdated += _ => events++;
        history.StopClock();
        text.SubmitCaption(1, "Final line.", "定稿。", true, recovered: mode == SpeechMode.Standard);
        text.SubmitCaption(1, "Replay", "重复", true);
        text.SubmitCaption(1, "Old draft", "", false);
        Assert.Equal(0, events);
        Assert.Equal(display, text.Snapshot());
        var saved = Assert.IsType<SpeechRecord>(history.Complete());
        Assert.Equal(101, saved.Lines.Count);
        Assert.Equal(new SpeechHistoryLine(TimeSpan.Zero, "Final line.", "定稿。", false), saved.Lines[0]);
        Assert.Equal(TimeSpan.FromSeconds(2), saved.Lines[1].Offset);
    }

    [Fact]
    public void Earlier_final_never_seen_in_the_display_is_preserved_in_record_order()
    {
        using var text = new SpeechTranscriptService(new(16000, 1), _clock);
        var history = new SpeechHistorySession(SpeechMode.Live, "zh", _clock);
        history.BeginPart(text);
        text.SubmitCaption(2, "Second", "第二", true);
        text.SubmitCaption(4, "Fourth", "第四", true);
        text.SubmitCaption(1, "First", "第一", true);
        text.SubmitCaption(3, "Third", "第三", true);
        Assert.Equal(4, Assert.Single(text.Snapshot()).SentenceId);
        var saved = Assert.IsType<SpeechRecord>(history.Complete());
        Assert.Equal(["第一", "第二", "第三", "第四"], saved.Lines.Select(l => l.Target));
    }

    [Theory]
    [InlineData("The boat is on the lake.", "The sky is clear.", "en")]
    [InlineData("The boat is on the lake.", "朝の散歩です。", "multi")]
    [InlineData("Hi.", "", "auto")]
    public void LabelsUseOnlyOriginalTextEvenOnTranslatedSearch(string first, string next, string expected)
    {
        var record = new SpeechRecord(Guid.NewGuid(), DateTimeOffset.UtcNow, TimeSpan.FromSeconds(3),
            SpeechMode.Standard, "zh", "清晨", [
                new(TimeSpan.Zero, first, "湖面", false),
                new(TimeSpan.FromSeconds(1), next, "搜索命中的译文", false)
            ]);
        Assert.Equal(expected, record.Summary().SourceLanguage);
        var match = record.Summary("命中");
        Assert.Equal(expected, match.SourceLanguage);
        Assert.Equal("搜索命中的译文", match.Preview);
    }

    [Theory]
    [InlineData(SpeechMode.Standard)]
    [InlineData(SpeechMode.Live)]
    public void CapturesLatestTextBeforeWindowEvictionIncludingTail(SpeechMode mode)
    {
        using var text = new SpeechTranscriptService(new(16000, 100, Mode: mode), _clock);
        var history = new SpeechHistorySession(mode, "zh", _clock);
        history.BeginPart(text);
        for (var i = 1; i <= 501; i++)
        {
            text.SubmitCaption(i, "draft", "", false);
            text.SubmitCaption(i, "Line " + i, "句子 " + i + "。", true);
            text.SubmitCaption(i, "stale", "", false);
            _clock.Advance(1);
        }
        history.StopClock();
        _clock.Advance(4);
        text.SubmitCaption(502, "The end.", "结束", true);
        Assert.Equal(100, text.Snapshot().Count);
        text.Dispose();
        var record = Assert.IsType<SpeechRecord>(history.Complete());
        Assert.Equal(502, record.Lines.Count);
        Assert.Equal(mode, record.Mode);
        Assert.Equal("句子 1", record.Title);
        Assert.Equal("Line 1", record.Lines[0].Source);
        Assert.Equal("结束", record.Lines[^1].Target);
        Assert.Equal(TimeSpan.FromSeconds(501), record.Duration);
        Assert.Equal(record.Duration, record.Lines[^1].Offset);
        Assert.Null(history.Complete());
    }

    [Fact]
    public void PauseAndContinueResetSentenceNumbersButKeepTextAndExcludePausedTime()
    {
        var history = new SpeechHistorySession(SpeechMode.Standard, "zh", _clock);
        using var first = new SpeechTranscriptService(new(16000, Mode: SpeechMode.Standard), _clock);
        history.BeginPart(first);
        first.SubmitCaption(1, "First", "", false);
        _clock.Advance(6);
        first.SubmitCaption(2, "Second", "二", true);
        history.StopClock();
        first.SubmitCaption(1, "First", "一", true, recovered: true);
        _clock.Advance(45);
        history.StopClock();
        using var second = new SpeechTranscriptService(new(16000, Mode: SpeechMode.Standard), _clock);
        history.BeginPart(second);
        _clock.Advance(1);
        second.SubmitCaption(1, "Again", "", false);
        _clock.Advance(2);
        var record = Assert.IsType<SpeechRecord>(history.Complete());
        Assert.Equal(["First", "Second", "Again"], record.Lines.Select(line => line.Source));
        Assert.Equal(["一", "二", ""], record.Lines.Select(line => line.Target));
        Assert.Equal([0d, 6d, 7d], record.Lines.Select(line => line.Offset.TotalSeconds));
        Assert.Equal(TimeSpan.FromSeconds(9), record.Duration);
    }

    [Fact]
    public void SameLanguageIsShownOnceWithoutLosingEitherRawText()
    {
        using var text = new SpeechTranscriptService(new(16000), _clock);
        var history = new SpeechHistorySession(SpeechMode.Live, "zh", _clock);
        history.BeginPart(text);
        text.SubmitCaption(1, "大家好", "大家好！", false);
        text.SubmitCaption(1, "大家好Welcome", "大家好！欢迎", true, new(3, 4));
        var record = Assert.IsType<SpeechRecord>(history.Complete());
        Assert.Equal(2, record.Lines.Count);
        Assert.True(record.Lines[0].IsSingleLanguage);
        Assert.False(record.Lines[1].IsSingleLanguage);
        Assert.Equal("大家好", record.Lines[0].Source);
        Assert.Equal("大家好！", record.Lines[0].Target);
        Assert.Equal(new CaptionText("", "大家好"), record.Lines[0].Bilingual());
        Assert.Equal(new CaptionText("Welcome", "欢迎"), record.Lines[1].Bilingual());
        Assert.Equal(new CaptionText("", "Hi"), new SpeechHistoryLine(TimeSpan.Zero, "Hi", "Hi", false).Bilingual());
        Assert.Equal("Welcome", record.Lines[1].Source);
        Assert.True(record.Matches("WELCOME"));
        Assert.Equal("欢迎", record.Summary("欢迎").Preview);
    }

    [Fact]
    public void EmptyDisabledAndRestartedSessionsStaySeparate()
    {
        using var first = new SpeechTranscriptService(new(16000), _clock);
        var empty = new SpeechHistorySession(SpeechMode.Live, "zh", _clock);
        empty.BeginPart(first);
        Assert.Null(empty.Complete());
        var off = new SpeechHistorySession(SpeechMode.Live, "zh", _clock);
        off.BeginPart(first);
        first.SubmitCaption(1, "private", "", false);
        off.Discard();
        first.SubmitCaption(1, "private", "旧", true);
        Assert.Null(off.Complete());
        Assert.Single(first.Snapshot());

        using var second = new SpeechTranscriptService(new(16000), _clock);
        var current = new SpeechHistorySession(SpeechMode.Live, "zh", _clock);
        current.BeginPart(second);
        second.SubmitCaption(1, "", "新", true);
        var record = Assert.IsType<SpeechRecord>(current.Complete());
        Assert.Equal("新", Assert.Single(record.Lines).Target);
    }

    private sealed class TestClock : TimeProvider
    {
        private long _seconds;
        public override long TimestampFrequency => 1;
        public override long GetTimestamp() => _seconds;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddSeconds(_seconds);
        public void Advance(int seconds) => _seconds += seconds;
    }
}
