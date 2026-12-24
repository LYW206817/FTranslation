using FastTranslation.Core.Speech;
using Xunit;

namespace FastTranslation.Core.Tests.Speech;

public sealed class LiveCaptionReadingTests
{
    private static SpeechTranscriptLine Pair(int id, string source, string target, bool final = false) =>
        new(id, source, target, final, DateTimeOffset.UnixEpoch);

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
    public void Different_sentences_never_mix_and_increments_do_not_extend_the_deadline()
    {
        var reading = new LiveCaptionReading();
        var first = Pair(1, "Keep the whole sentence.", "让正在阅读的人能够看到这一句话的完整内容。", true);
        reading.Present(first, default, 0);
        var next = Pair(2, "Next.", "下");
        Assert.Equal(650, reading.Present(next, default, 596).WaitMs);
        var final = next with { Target = "下一幕。", IsFinal = true };
        Assert.Equal(46, reading.Present(final, default, 1200).WaitMs);
        Assert.Equal((new CaptionText("Next.", "下一幕。"), 0), reading.Present(final, default, 1246));
    }

    [Fact]
    public void A_burst_skips_pending_work_and_restart_drops_the_deadline()
    {
        var reading = new LiveCaptionReading();
        var first = Pair(1, "First.", "第一句。", true);
        var second = Pair(2, "Next.", "第二句。", true);
        var third = Pair(3, "Last.", "第三句。", true);
        reading.Present(first, default, 0);
        Assert.Equal(100, reading.Present(second, default, 900).WaitMs);
        Assert.Equal((third.MovieText(), 0), reading.Present(third, default, 950));
        Assert.True(reading.Present(first with { SentenceId = 4 }, default, 1000).WaitMs > 0);
        reading.Reset();
        Assert.Equal((second.MovieText(), 0), reading.Present(second, default, 1100));
    }

    [Fact]
    public void Long_lines_get_reading_time_but_are_not_prepended_to_the_next_fragment()
    {
        var reading = new LiveCaptionReading();
        var first = Pair(1, "First. ", new string('字', 25), true);
        reading.Present(first, default, 0);
        Assert.Equal(650, reading.Present(Pair(2, "Second.", "下一句。"), default, 622).WaitMs);
        reading.Reset();
        reading.Present(first with { IsFinal = false }, default, 0);
        var next = Pair(1, first.Source + "Next.", first.Target + "继续。") with { Cue = new(7, 25) };
        Assert.Equal((new CaptionText("Next.", "继续。"), 0), reading.Present(next, default, 622));
    }
}
