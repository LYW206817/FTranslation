using Xunit;

namespace FastTranslation.Platform.Windows.Tests;

public sealed class ReadAloudTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    [Theory]
    [InlineData("书架旁有一盆薄荷。", null, "zh")]
    [InlineData("calendar", "auto", "en")]
    [InlineData("The pen is on the shelf.", null, "en")]
    [InlineData("一緒に行こう", null, "ja")]
    [InlineData("Bonjour", "French", "fr")]
    [InlineData("Berlin", "de", "de")]
    [InlineData("reading", "Chinese", "zh")]
    [InlineData("unknown", "unlisted", null)]
    [InlineData("—", null, null)]
    public void Resolves_the_result_language_or_detects_the_current_text(string text, string? hint, string? expected) =>
        Assert.Equal(expected, SystemSpeechReadAloudPlayer.ResolveLanguage(text, hint));

    [Fact]
    public void Prefers_mainland_Chinese_and_US_English_without_crossing_languages()
    {
        (string Name, string Culture)[] voices =
            [("tw", "zh-TW"), ("uk", "en-GB"), ("us", "en-US"), ("cn", "zh-CN")];
        Assert.Equal("cn", SystemSpeechReadAloudPlayer.SelectVoice(voices, "zh"));
        Assert.Equal("us", SystemSpeechReadAloudPlayer.SelectVoice(voices, "en"));
        Assert.Equal("uk", SystemSpeechReadAloudPlayer.SelectVoice(voices[..2], "en"));
        Assert.Null(SystemSpeechReadAloudPlayer.SelectVoice(voices, "ja"));
        Assert.Null(SystemSpeechReadAloudPlayer.SelectVoice([], "en"));
    }

    [Fact]
    public async Task Second_click_requests_stop_but_capture_waits_for_output_release()
    {
        var device = new Device();
        var reader = device.CreateReader();
        var input = new object();

        var first = reader.ToggleAsync(input, "source", null);
        var token = await device.Started.Task.WaitAsync(Timeout);
        var second = reader.ToggleAsync(input, "source", null);
        var stopped = reader.StopAllAsync();

        Assert.True(token.IsCancellationRequested);
        Assert.False(reader.IsPlaying(input));
        Assert.False(stopped.IsCompleted);
        device.Released.SetResult(true);
        await Task.WhenAll(first, second, stopped).WaitAsync(Timeout);
        Assert.Equal(["source"], device.Texts);
        Assert.Empty(device.Notices);
    }

    [Fact]
    public async Task Only_newest_request_plays_after_release_and_old_owner_cannot_cancel_it()
    {
        var device = new Device();
        var reader = device.CreateReader();
        var card = new object();
        var shot = new object();
        var first = reader.ToggleAsync(card, "first", null);
        var token = await device.Started.Task.WaitAsync(Timeout);
        var queued = reader.ToggleAsync(shot, "superseded", null);
        var last = reader.ToggleAsync(card, "last", "Chinese");
        reader.StopOwned(shot);

        Assert.True(token.IsCancellationRequested);
        Assert.True(reader.IsPlaying(card));
        Assert.Equal(["first"], device.Texts);
        device.Released.SetException(new InvalidOperationException("Cancelled output."));
        await Task.WhenAll(first, queued, last).WaitAsync(Timeout);
        Assert.Equal(["first", "last"], device.Texts);
        Assert.Empty(device.Notices);
        Assert.False(reader.IsPlaying(card));
    }

    [Fact]
    public async Task Capture_blocks_clicks_and_does_not_resume_an_old_queued_request()
    {
        var device = new Device();
        var reader = device.CreateReader();
        var first = reader.ToggleAsync(new object(), "first", null);
        await device.Started.Task.WaitAsync(Timeout);
        var second = reader.ToggleAsync(new object(), "queued", null);
        device.Capturing = true;
        await reader.ToggleAsync(new object(), "during", null).WaitAsync(Timeout);
        device.Released.SetResult(true);
        await Task.WhenAll(first, second).WaitAsync(Timeout);
        Assert.Equal(["first"], device.Texts);
        Assert.All(device.Notices, n => Assert.Contains("语音翻译", n));
        Assert.Equal(2, device.Notices.Count);

        device.Capturing = false;
        await reader.ToggleAsync(new object(), "new", null).WaitAsync(Timeout);
        Assert.Equal(["first", "new"], device.Texts);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Unavailable_voice_or_failed_device_releases_the_button_for_retry(bool fails)
    {
        var device = new Device();
        var reader = device.CreateReader();
        var owner = new object();
        var first = reader.ToggleAsync(owner, "first", null);
        await device.Started.Task.WaitAsync(Timeout);
        if (fails) device.Released.SetException(new InvalidOperationException("Device unavailable."));
        else device.Released.SetResult(false);

        await first.WaitAsync(Timeout);
        Assert.False(reader.IsPlaying(owner));
        Assert.Contains(fails ? "播放设备" : "朗读音色", Assert.Single(device.Notices));
        await reader.ToggleAsync(owner, "retry", null).WaitAsync(Timeout);
        Assert.Equal(["first", "retry"], device.Texts);
    }

    private sealed class Device
    {
        public bool Capturing { get; set; }
        public List<string> Texts { get; } = [];
        public List<string> Notices { get; } = [];
        public TaskCompletionSource<CancellationToken> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> Released { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public WindowsReadAloud CreateReader() => new(() => Capturing, Notices.Add, (text, _, token) =>
        {
            Texts.Add(text);
            return Started.TrySetResult(token) ? Released.Task : Task.FromResult(true);
        });
    }
}
