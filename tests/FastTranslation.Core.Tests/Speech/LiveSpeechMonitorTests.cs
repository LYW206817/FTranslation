using System.Buffers.Binary;
using FastTranslation.Core.Speech;
using Xunit;

namespace FastTranslation.Core.Tests.Speech;

public sealed class LiveSpeechMonitorTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Silence_and_steady_tones_do_not_count_as_sustained_speech(bool tone)
    {
        var monitor = new LiveSpeechMonitor();
        var packet = tone ? Sound(false) : new byte[1280];
        for (var i = 0; i < 250; i++) monitor.ObservePacket(packet);
        Assert.Equal(LiveSpeechStatus.Listening, monitor.Status);
    }

    [Fact]
    public void Missing_tracks_are_independent_and_old_streams_cannot_restore_them()
    {
        var monitor = new LiveSpeechMonitor();
        var voice = Sound(true);
        monitor.Reset(65537);
        for (var i = 0; i < 75; i++) monitor.ObservePacket(voice);
        Assert.Equal(LiveSpeechStatus.WaitingForBoth, monitor.Status);
        monitor.ObserveLine(new(1, "Old", "旧", true, DateTimeOffset.Now));
        Assert.Equal(LiveSpeechStatus.WaitingForBoth, monitor.Status);
        monitor.ObserveLine(new(65538, "New", "", false, DateTimeOffset.Now));
        Assert.Equal(LiveSpeechStatus.Translating, monitor.Status);
        monitor.ObserveLine(new(65538, "New", "新", false, DateTimeOffset.Now));
        Assert.Equal(LiveSpeechStatus.Recognizing, monitor.Status);
        for (var i = 0; i < 75; i++) monitor.ObservePacket(voice);
        monitor.ObserveLine(new(65538, "New.", "新的", false, DateTimeOffset.Now));
        Assert.Equal(LiveSpeechStatus.WaitingForSource, monitor.Status);
        for (var i = 0; i < 40; i++) monitor.ObservePacket(new byte[1280]);
        Assert.Equal(LiveSpeechStatus.Listening, monitor.Status);
        monitor.Reset(0, reconnecting: true);
        Assert.Equal(LiveSpeechStatus.Reconnecting, monitor.Status);
    }

    [Fact]
    public void Same_language_does_not_wait_for_a_redundant_translation()
    {
        var monitor = new LiveSpeechMonitor();
        var voice = Sound(true);
        for (var i = 0; i < 75; i++) monitor.ObservePacket(voice);
        monitor.ObserveLine(new(1, "今天阳光明媚", "", false, DateTimeOffset.Now) { LiveLanguage = "zh" });
        Assert.Equal(LiveSpeechStatus.Recognizing, monitor.Status);
    }

    [Theory]
    [InlineData(2, LiveSpeechStatus.WaitingForBoth)]
    [InlineData(3, LiveSpeechStatus.Recognizing)]
    public void Intermittent_sound_needs_both_elapsed_audio_and_enough_voice(int stride, LiveSpeechStatus expected)
    {
        var monitor = new LiveSpeechMonitor();
        monitor.ObserveLine(new(1, "Hello", "你好", true, DateTimeOffset.Now));
        var voice = Sound(true);
        var quiet = new byte[1280];
        for (var i = 0; i < 69; i++) monitor.ObservePacket(i % stride == 0 ? voice : quiet);
        Assert.Equal(LiveSpeechStatus.Recognizing, monitor.Status);
        monitor.ObservePacket(quiet);
        Assert.Equal(expected, monitor.Status);
        monitor.ObserveLine(new(2, "More", "", false, DateTimeOffset.Now));
        Assert.Equal(LiveSpeechStatus.Recognizing, monitor.Status);
        for (var i = 0; i < 40; i++) monitor.ObservePacket(quiet);
        monitor.ObservePacket(voice);
        Assert.Equal(LiveSpeechStatus.Listening, monitor.Status);
    }

    [Fact]
    public void Quiet_tail_cannot_finish_the_mixed_audio_window()
    {
        var monitor = new LiveSpeechMonitor();
        monitor.ObserveLine(new(1, "Hello", "你好", true, DateTimeOffset.Now));
        var voice = Sound(true);
        for (var i = 0; i < 38; i++) monitor.ObservePacket(voice);
        for (var i = 0; i < 33; i++) monitor.ObservePacket(new byte[1280]);
        Assert.Equal(LiveSpeechStatus.Recognizing, monitor.Status);
    }

    private static byte[] Sound(bool modulated)
    {
        var bytes = new byte[1280];
        for (var i = 0; i < 640; i++)
        {
            var amplitude = modulated && i < 320 ? 1200 : 4500;
            var sample = (short)(amplitude * Math.Sin(2 * Math.PI * 400 * i / 16000));
            BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(i * 2), sample);
        }
        return bytes;
    }
}
