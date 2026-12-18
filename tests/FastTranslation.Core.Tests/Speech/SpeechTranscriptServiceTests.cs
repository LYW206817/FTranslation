using FastTranslation.Core.Speech;
using Xunit;

namespace FastTranslation.Core.Tests.Speech;

public sealed class SpeechTranscriptServiceTests
{
    [Fact]
    public void Duplicate_drafts_and_replayed_finals_do_not_replace_current_snapshots()
    {
        using var service = new SpeechTranscriptService(new SpeechSessionOptions(16000));
        var updates = new List<SpeechTranscriptLine>();
        service.LineUpdated += updates.Add;
        service.SubmitCaption(0, "Rain", "", false);
        service.SubmitCaption(0, "Rain", "", false);
        service.SubmitCaption(0, "Rain.", "下雨了。", true);
        service.SubmitCaption(0, "Rain", "", false);
        service.SubmitCaption(0, "Rain.", "下雨了。", true);
        service.SubmitCaption(1, "Rain.", "下雨了。", true);

        Assert.Equal(3, updates.Count);
        Assert.False(service.IsCurrent(updates[0]));
        Assert.True(service.IsCurrent(updates[1]));
        Assert.Equal([0, 1], service.Snapshot().Select(line => line.SentenceId));

        service.Dispose();
        service.SubmitCaption(2, "Late", "迟到", true);
        Assert.False(service.IsCurrent(updates[2]));
        Assert.Equal(3, updates.Count);
    }

    /// <summary>v106: 终稿无译文要标「未翻译」；草稿不能标，否则译文回来前每句都闪一次。</summary>
    [Theory]
    [InlineData(false, "", false)]
    [InlineData(false, "译文", false)]
    [InlineData(true, "", true)]
    [InlineData(true, "   ", true)]
    [InlineData(true, "译文", false)]
    public void Untranslated_is_only_final_lines_without_a_target(bool final, string target, bool expected)
    {
        var line = new SpeechTranscriptLine(1, "source", target, final, DateTimeOffset.UnixEpoch);

        Assert.Equal(expected, line.IsUntranslated);
    }
}
