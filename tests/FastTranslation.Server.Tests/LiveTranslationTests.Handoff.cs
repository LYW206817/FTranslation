using System.Net.WebSockets;
using FastTranslation.Server.Domain;
using FastTranslation.Server.Gateway;
using Xunit;

namespace FastTranslation.Server.Tests;

public sealed partial class LiveTranslationSwitchTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Transport_lead_only_overlaps_active_audio_on_slow_linksAsync(bool slow)
    {
        using var factory = new LiveFactory { InitialConnectDelay = slow ? TimeSpan.FromMilliseconds(550) : TimeSpan.Zero };
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Free);
        using var client = await OpenSwitchAsync(factory, http, 20);
        using var old = factory.UpstreamSocket;
        using var next = AttachNext(factory);
        var open = factory.OnSwitch!;
        factory.OnSwitch = async ct =>
        {
            await Task.Delay(160, ct);
            return await open(ct);
        };
        var attempts = 0;
        factory.OnPrepare = _ => Interlocked.Increment(ref attempts);
        var clear = Tone(0, 6000);
        for (var i = 0; i < 9; i++) await ForwardAsync(client, old, clear);
        Assert.Equal(0, Volatile.Read(ref attempts));
        await PreviousWordsAsync(client, old);
        for (var i = 0; i < 3; i++) Assert.Equal(clear, await ForwardAsync(client, old, clear));
        Assert.Equal(slow ? 1 : 0, Volatile.Read(ref attempts));
        Assert.Equal(1, factory.Connections);
        await ForwardAsync(client, old, new byte[1280 * 3]);
        Assert.Equal(1, Volatile.Read(ref attempts));
        await SwitchAndForwardAsync(client, old, next);
        var hint = await ReceiveAsync(client, "speechResumed");
        Assert.InRange(hint.GetProperty("switchWaitMs").GetInt32(), 120, 2500);
        await old.SendTextAsync(FinishedStream);
        await FinishLiveAsync(client, next, 13);
        Assert.Equal(2, factory.Connections);
        Assert.Equal(260, await BilledCharsAsync(http));
    }

    [Fact]
    public async Task A_slow_transport_cannot_stay_prepared_when_the_desktop_stops_sendingAsync()
    {
        using var factory = new LiveFactory { InitialConnectDelay = TimeSpan.FromMilliseconds(550) };
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Free);
        using var client = await OpenSwitchAsync(factory, http, 20);
        using var old = factory.UpstreamSocket;
        var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        factory.OnPrepare = ct => ct.Register(() => canceled.TrySetResult());
        await SendMusicAsync(client, old, true, false, 1);
        await canceled.Task.WaitAsync(TimeSpan.FromSeconds(4));
        Assert.Equal(1, factory.Connections);
        await FinishLiveAsync(client, old, 10);
        Assert.Equal(200, await BilledCharsAsync(http));
    }

    [Theory]
    [InlineData(399, false)]
    [InlineData(400, true)]
    public void Only_a_slow_first_connection_can_prepare_before_a_gap(int elapsedMs, bool expected)
    {
        var policy = new LiveSwitchPolicy();
        policy.ObserveColdConnect(TimeSpan.FromMilliseconds(elapsedMs));
        var audio = new LiveAudioBreak();
        var voice = Tone(0, 6100);
        for (var i = 0; i < 7; i++) audio.Observe(voice);
        policy.Progress(audio);
        Assert.False(policy.ShouldPrepare(audio, false, false));
        audio.Observe(voice);
        Assert.Equal(expected, policy.ShouldPrepare(audio, false, false));
        Assert.False(policy.ShouldSwitch(audio, false));
        audio.Observe(voice);
        Assert.False(policy.ShouldPrepare(audio, false, false));
    }

    [Fact]
    public async Task Active_packets_extend_slow_preparation_but_cannot_renew_it_indefinitelyAsync()
    {
        var clock = new PreparationClock();
        using var factory = new LiveFactory { InitialConnectDelay = TimeSpan.FromMilliseconds(550), PreparationClock = clock };
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Free);
        using var client = await OpenSwitchAsync(factory, http, 20);
        using var old = factory.UpstreamSocket;
        var age = new TaskCompletionSource<TimeSpan>(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;
        factory.OnPrepare = ct =>
        {
            Interlocked.Increment(ref attempts);
            var started = clock.GetTimestamp();
            ct.Register(() => age.TrySetResult(clock.GetElapsedTime(started)));
        };
        await SendMusicAsync(client, old, true, false, 1);
        // 音频只增加 520 ms，每次确认上一帧被转发后才推进预连接时钟。另有真实的空闲超时用例。
        var packet = Tone(0, 6000)[..1280];
        for (var i = 0; i < 13; i++)
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            Assert.Equal(i >= 11, age.Task.IsCompleted);
            Assert.Equal(packet, await ForwardAsync(client, old, packet));
        }
        var elapsed = await age.Task.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.InRange(elapsed.TotalSeconds, 11.8, 13.5);
        Assert.Equal(1, Volatile.Read(ref attempts));
        Assert.Equal(1, factory.Connections);
        await FinishLiveAsync(client, old, 11);
    }

    [Fact]
    public async Task A_slow_transport_releases_its_preparation_after_two_seconds_of_silenceAsync()
    {
        using var factory = new LiveFactory { InitialConnectDelay = TimeSpan.FromMilliseconds(550) };
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Free);
        using var client = await OpenSwitchAsync(factory, http, 20);
        using var old = factory.UpstreamSocket;
        var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        factory.OnPrepare = ct => ct.Register(() => canceled.TrySetResult());
        await SendMusicAsync(client, old, true, false, 1);
        for (var i = 0; i < 2; i++) await ForwardAsync(client, old, new byte[32000]);
        Assert.False(canceled.Task.IsCompleted);
        await ForwardAsync(client, old, new byte[1280]);
        await canceled.Task.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(1, factory.Connections);
        await FinishLiveAsync(client, old, 13);
        Assert.Equal(260, await BilledCharsAsync(http));
    }

    [Fact]
    public async Task A_quiet_beat_does_not_erase_the_music_on_both_sidesAsync()
    {
        using var factory = new LiveFactory(maxSeconds: 45);
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Free);
        using var client = await OpenSwitchAsync(factory, http, 20);
        using var old = factory.UpstreamSocket;
        using var next = AttachNext(factory);
        await SendMusicAsync(client, old, true, false, 6);
        await ForwardAsync(client, old, Tone(12000, 4000));
        await ForwardAsync(client, old, new byte[6400]);
        await ForwardAsync(client, old, Tone(12000, 4000));
        Assert.Equal(1, factory.Connections);
        await ForwardAsync(client, old, new byte[5120]);
        await SwitchAndForwardAsync(client, old, next);
        await ReceiveAsync(client, "speechResumed");
        await old.SendTextAsync(FinishedStream);
        // 原链已有字幕，按 17.36 秒送音兜底。新链正常结束，无字且无回执，不重复计入。
        await FinishLiveAsync(client, next, 18);
        Assert.Equal(2, factory.Connections);
        Assert.Equal(360, await BilledCharsAsync(http));
    }

    [Theory]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    [InlineData(false, false, false)]
    public void Only_music_recovery_releases_the_next_confirmed_cut_early(bool music, bool speaking, bool expected)
    {
        var policy = new LiveSwitchPolicy();
        var audio = new LiveAudioBreak();
        var voice = Tone(0, 6100);
        for (var i = 0; i < 9; i++) audio.Observe(voice);
        policy.Progress(audio);
        for (var i = 0; i < 7; i++) audio.Observe(voice);
        audio.Observe(new byte[1280 * 4]);
        audio.Observe(voice.AsSpan(0, 1280));
        Assert.Equal(expected, policy.ShouldSwitch(audio, speaking, music));
        if (!expected) return;
        policy.Switched();
        audio = new LiveAudioBreak();
        for (var i = 0; i < 5; i++) audio.Observe(voice);
        policy.Progress(audio);
        audio.Observe(new byte[1280 * 4]);
        audio.Observe(voice.AsSpan(0, 1280));
        Assert.False(policy.ShouldSwitch(audio, false));
        audio.Observe(voice);
        audio.Observe(new byte[1280 * 4]);
        audio.Observe(voice.AsSpan(0, 1280));
        Assert.True(policy.ShouldSwitch(audio, false));
    }

    [Fact]
    public async Task Sustained_bass_then_a_clean_cut_recovers_and_the_next_clip_still_isolatesAsync()
    {
        using var factory = new LiveFactory(maxSeconds: 45);
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Free);
        using var client = await OpenSwitchAsync(factory, http, 20);
        using var old = factory.UpstreamSocket;
        using var next = AttachNext(factory);
        await SendMusicAsync(client, old, true, true, 8);
        await ForwardAsync(client, old, new byte[1280 * 4]);
        Assert.Equal(1, factory.Connections);
        await SwitchAndForwardAsync(client, old, next);
        var first = await ReceiveAsync(client, "speechResumed");
        await old.SendTextAsync(FinishedStream);
        await ReportAsync(next, 7, 1);
        await ReceiveAsync(client, "usage");
        using var third = AttachNext(factory);
        var clear = Tone(0, 6000);
        for (var i = 0; i < 5; i++) await ForwardAsync(client, next, clear);
        await next.SendTextAsync("""{"type":"input_audio_buffer.speech_started","item_id":"s","audio_start_ms":5880}""");
        await next.SendTextAsync("""{"type":"conversation.item.input_audio_transcription.delta","item_id":"s","delta":"Back"}""");
        Assert.Equal(first.Number("id"), (await ReceiveAsync(client, "caption")).Number("id"));
        await ForwardAsync(client, next, clear);
        await ForwardAsync(client, next, new byte[1280 * 4]);
        await SwitchAndForwardAsync(client, next, third);
        Assert.True((await ReceiveAsync(client, "speechResumed")).Number("id") > first.Number("id"));
        await next.SendTextAsync(FinishedStream);
        await FinishLiveAsync(client, third, 19);
        Assert.Equal(3, factory.Connections);
        Assert.Equal(380, await BilledCharsAsync(http));
    }

    [Theory]
    [InlineData(false, true, 8, 160)]
    [InlineData(true, false, 8, 160)]
    [InlineData(true, true, 8, 40)]
    [InlineData(true, true, 14, 160)]
    public async Task Music_and_stale_words_cannot_trigger_an_unconfirmed_switchAsync(bool words, bool bass, int seconds, int gap)
    {
        using var factory = new LiveFactory(maxSeconds: 45);
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Free);
        using var client = await OpenSwitchAsync(factory, http, 20);
        using var old = factory.UpstreamSocket;
        using var next = AttachNext(factory);
        await SendMusicAsync(client, old, words, bass, seconds);
        await ForwardAsync(client, old, new byte[gap * 32]);
        await ForwardAsync(client, old, Tone(0, 6000)[..1280]);
        Assert.Equal(1, factory.Connections);
        await FinishLiveAsync(client, old, words ? 10 + seconds : 0);
    }

    private static async Task SendMusicAsync(WebSocket client, WebSocket old, bool words, bool bass, int seconds)
    {
        var clear = Tone(0, 6000);
        for (var i = 0; i < 9; i++) await ForwardAsync(client, old, clear);
        if (words) await PreviousWordsAsync(client, old);
        var bed = bass ? Tone(12000, 4000) : clear;
        for (var i = 0; i < seconds; i++) await ForwardAsync(client, old, bed);
    }

    private static async Task PreviousWordsAsync(WebSocket client, WebSocket old)
    {
        await old.SendTextAsync("""{"type":"input_audio_buffer.speech_started","item_id":"s","audio_start_ms":8400}""");
        await old.SendTextAsync("""{"type":"input_audio_buffer.speech_stopped","item_id":"s","audio_end_ms":8960}""");
        await old.SendTextAsync("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"s","transcript":"Old."}""");
        await CaptionAsync(client, 1, "Old.", "", false);
    }
}
