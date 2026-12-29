using System.Collections.Concurrent;
using System.Net.WebSockets;
using FastTranslation.Core.Speech;
using Xunit;

namespace FastTranslation.Core.Tests.Speech;

public sealed class SpeechCoordinatorTests
{
    private static readonly SilentTimeProvider SilentTime = new();

    /// <summary>定时器永不触发，用于区分主动送音和等下一拍的行为。</summary>
    private sealed class SilentTimeProvider : TimeProvider
    {
        public long ElapsedMilliseconds { get; set; }
        public override long GetTimestamp() => base.GetTimestamp() + ElapsedMilliseconds * TimestampFrequency / 1000;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
            => new SilentTimer();
    }

    private sealed class ManualWriteDeadline : TimeProvider
    {
        private Action? _expire;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (period != Timeout.InfiniteTimeSpan) return base.CreateTimer(callback, state, dueTime, period);
            _expire = () => callback(state);
            return new SilentTimer();
        }

        public void Expire() => Interlocked.Exchange(ref _expire, null)?.Invoke();
    }

    private sealed class SilentTimer : ITimer
    {
        public bool Change(TimeSpan dueTime, TimeSpan period) => true;
        public void Dispose() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static SpeechSessionOptions Options() => new(16_000);

    [Fact]
    public async Task Four_capture_blocks_form_one_packet_and_stop_flushes_the_unpadded_tail()
    {
        var transport = new FakeTransport();
        using var subtitles = new SpeechTranscriptService(Options());
        await using var coordinator = new SpeechTranslationCoordinator(transport, subtitles, SilentTime);
        await coordinator.StartAsync(Options());

        var audio = Enumerable.Range(0, 1600).Select(i => (byte)(i % 251)).ToArray();
        for (var offset = 0; offset < audio.Length; offset += 320)
            coordinator.PushAudio(audio[offset..(offset + 320)]);
        await WaitUntilAsync(() => !transport.SentAudio.IsEmpty);
        transport.OnStop = () => Assert.Equal(audio, transport.SentAudio.SelectMany(b => b));
        await coordinator.StopAsync();

        Assert.Equal([1280, 320], transport.SentAudio.Select(b => b.Length));
    }

    [Fact]
    public async Task Uneven_capture_blocks_are_split_on_pcm_boundaries_without_losing_samples()
    {
        var transport = new FakeTransport();
        using var subtitles = new SpeechTranscriptService(Options());
        await using var coordinator = new SpeechTranslationCoordinator(transport, subtitles, SilentTime);
        await coordinator.StartAsync(Options());
        var audio = Enumerable.Range(0, 2684).Select(i => (byte)(i % 227)).ToArray();
        coordinator.PushAudio(audio[..318]);
        coordinator.PushAudio(audio[318..2600]);
        coordinator.PushAudio(audio[2600..]);
        await coordinator.StopAsync();

        Assert.Equal([1280, 1280, 124], transport.SentAudio.Select(b => b.Length));
        Assert.Equal(audio, transport.SentAudio.SelectMany(b => b));
    }

    [Fact]
    public async Task A_short_block_before_an_idle_device_is_sent_without_waiting_for_stop()
    {
        var transport = new FakeTransport();
        using var subtitles = new SpeechTranscriptService(Options());
        await using var coordinator = new SpeechTranslationCoordinator(transport, subtitles);
        await coordinator.StartAsync(Options());
        coordinator.PushAudio(new byte[320]);
        await WaitUntilAsync(() => !transport.SentAudio.IsEmpty);
        Assert.Equal(320, Assert.Single(transport.SentAudio).Length);
    }

    [Fact]
    public async Task Buffers_audio_until_ready_then_pumps_it()
    {
        var transport = new FakeTransport { AutoReady = false };
        using var subtitles = new SpeechTranscriptService(Options());
        await using var coordinator = new SpeechTranslationCoordinator(transport, subtitles, SilentTime);

        var starting = coordinator.StartAsync(Options());
        var packet = new byte[1280];
        packet[0] = 1;
        coordinator.PushAudio(packet);
        Assert.False(starting.IsCompleted);
        await coordinator.DrainAudioForTestAsync();
        Assert.Empty(transport.SentAudio);

        transport.Emit(new(SpeechTransportKind.Ready, TargetLanguage: "zh"));
        await starting;
        await coordinator.DrainAudioForTestAsync();
        Assert.Equal(packet, Assert.Single(transport.SentAudio));
    }

    [Fact]
    public async Task Error_event_fails_the_session_and_stops_the_pump()
    {
        var transport = new FakeTransport();
        using var subtitles = new SpeechTranscriptService(Options());
        await using var coordinator = new SpeechTranslationCoordinator(transport, subtitles, SilentTime);
        await coordinator.StartAsync(Options());
        var failures = new List<string>();
        coordinator.Failed += failures.Add;

        transport.Emit(new SpeechTransportEvent(SpeechTransportKind.Error, Code: "task_failed", Message: "boom"));
        await WaitUntilAsync(() => coordinator.State == SpeechCoordinatorState.Failed);
        Assert.Equal(["boom"], failures);

        coordinator.PushAudio(new byte[] { 9 });
        await coordinator.DrainAudioForTestAsync();
        Assert.Empty(transport.SentAudio);
    }

    [Fact]
    public async Task Transport_refusal_message_is_reported_verbatim()
    {
        // 网关在升级前以普通 HTTP 拒绝(额度用完/服务未开)，传输层把它翻成带语义的
        // InvalidOperationException；协调器必须原样上屏，不能换成「无法连接」蒙混
        var transport = new FakeTransport { ConnectFailure = "语音额度已用完,请下月再来" };
        using var subtitles = new SpeechTranscriptService(Options());
        await using var coordinator = new SpeechTranslationCoordinator(transport, subtitles, SilentTime);
        var failures = new List<string>();
        coordinator.Failed += failures.Add;

        await coordinator.StartAsync(Options());
        await WaitUntilAsync(() => coordinator.State == SpeechCoordinatorState.Failed);
        Assert.Equal(["语音额度已用完,请下月再来"], failures);
    }

    [Fact]
    public async Task Reconnects_once_and_replays_pending_audio_in_order()
    {
        var transport = new FakeTransport();
        using var subtitles = new SpeechTranscriptService(Options());
        await using var coordinator = new SpeechTranslationCoordinator(transport, subtitles);
        var announcements = new List<LiveResume?>();
        coordinator.LiveResumeChanged += announcements.Add;
        await coordinator.StartAsync(Options());

        transport.Emit(new SpeechTransportEvent(SpeechTransportKind.Caption, 1, "第一句", IsFinal: true, Target: "First sentence."));
        coordinator.PushAudio(new byte[] { 1 });
        await WaitUntilAsync(() => transport.SentAudio.Count == 1);
        Assert.Equal("First sentence.", subtitles.Snapshot().Single().Target);

        transport.Emit(new(SpeechTransportKind.SpeechResumed, 8));
        transport.FailNextSend = true;
        coordinator.PushAudio(new byte[] { 2 });
        await WaitUntilAsync(() => transport.ConnectCount == 2 && coordinator.State == SpeechCoordinatorState.Streaming);
        await WaitUntilAsync(() => transport.SentAudio.Count == 2);
        // 未确认的第 2 块被原样重放,而已确认的第 1 块不重发。
        Assert.Equal([new byte[] { 1 }, new byte[] { 2 }], transport.SentAudio);

        transport.Emit(new SpeechTransportEvent(SpeechTransportKind.Caption, 1, "重连后第一句", IsFinal: true));
        Assert.Equal(2, subtitles.Snapshot().Count);
        Assert.Equal(2, subtitles.Snapshot()[1].SentenceId);
        Assert.Equal([new LiveResume(8), null], announcements);
    }

    [Fact]
    public async Task A_stuck_audio_write_reconnects_and_sends_the_next_video_without_repeating_uncertain_audio()
    {
        var clock = new ManualWriteDeadline();
        var sending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var transport = new FakeTransport
        {
            HoldFirst = token =>
            {
                sending.SetResult();
                return release.Task.WaitAsync(token);
            }
        };
        using var subtitles = new SpeechTranscriptService(Options());
        await using var coordinator = new SpeechTranslationCoordinator(transport, subtitles, clock);
        await coordinator.StartAsync(Options());
        transport.Emit(new(SpeechTransportKind.Caption, 1, "Before", IsFinal: true, Target: "切换前"));

        var previous = new byte[1280];
        var next = new byte[1280];
        next[0] = 1;
        coordinator.PushAudio(previous);
        await sending.Task.WaitAsync(TimeSpan.FromSeconds(2));
        coordinator.PushAudio(next);

        try
        {
            clock.Expire();
            await WaitUntilAsync(() => transport.ConnectCount == 2 && coordinator.State == SpeechCoordinatorState.Streaming);
            await WaitUntilAsync(() => transport.SentAudio.Count == 2);
            transport.Emit(new(SpeechTransportKind.Caption, 1, "After", IsFinal: true, Target: "切换后"));

            Assert.Equal([previous, next], transport.SentAudio);
            Assert.Equal(["切换前", "切换后"], subtitles.Snapshot().Select(line => line.Target));
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Fact]
    public async Task A_failed_network_probe_at_start_reports_a_safe_error_without_sending_audio()
    {
        var transport = new FakeTransport { OnConnect = _ => throw new HttpRequestException("probe details") };
        using var subtitles = new SpeechTranscriptService(Options());
        await using var coordinator = new SpeechTranslationCoordinator(transport, subtitles, SilentTime);
        var failures = new List<string>();
        coordinator.Failed += failures.Add;
        await coordinator.StartAsync(Options());
        Assert.Equal(SpeechCoordinatorState.Failed, coordinator.State);
        Assert.DoesNotContain("probe details", Assert.Single(failures));
        Assert.Empty(transport.SentAudio);
    }

    [Theory]
    [InlineData("timeout")]
    [InlineData("http")]
    [InlineData("io")]
    [InlineData("token-response")]
    public async Task Failed_reconnect_after_an_audio_gap_does_not_stay_connecting(string cause)
    {
        var clock = new SilentTimeProvider();
        var transport = new FakeTransport();
        using var subtitles = new SpeechTranscriptService(Options());
        await using var coordinator = new SpeechTranslationCoordinator(transport, subtitles, clock);
        var failures = new List<string>();
        coordinator.Failed += failures.Add;
        await coordinator.StartAsync(Options());
        transport.Emit(new(SpeechTransportKind.Caption, 1, "Before", IsFinal: true, Target: "之前"));
        transport.Emit(new(SpeechTransportKind.Usage, Seconds: 10));
        transport.FailNextSend = true;
        Exception error = cause switch
        {
            "timeout" => new TaskCanceledException("probe details"),
            "http" => new HttpRequestException("probe details"),
            "io" => new IOException("probe details"),
            _ => new System.Text.Json.JsonException("probe details")
        };
        transport.OnConnect = _ => throw error;
        coordinator.PushAudio([1, 2]);
        clock.ElapsedMilliseconds = 100;
        await coordinator.DrainAudioForTestAsync();
        Assert.Equal(SpeechCoordinatorState.Failed, coordinator.State);
        Assert.DoesNotContain("probe details", Assert.Single(failures));
        coordinator.PushAudio(new byte[1280]);
        await coordinator.DrainAudioForTestAsync();
        Assert.Equal(2, transport.ConnectCount);
        Assert.Empty(transport.SentAudio);
        Assert.Equal("之前", Assert.Single(subtitles.Snapshot()).Target);
        Assert.Equal(10 * Options().QuotedCharsPerSecond, coordinator.SessionBillableChars);
    }

    [Fact]
    public async Task Stop_during_reconnect_cancels_the_probe_without_failure_or_replay()
    {
        var clock = new SilentTimeProvider();
        var transport = new FakeTransport { FailNextSend = true };
        using var subtitles = new SpeechTranscriptService(Options());
        await using var coordinator = new SpeechTranslationCoordinator(transport, subtitles, clock);
        var failures = new List<string>();
        coordinator.Failed += failures.Add;
        await coordinator.StartAsync(Options());
        transport.OnConnect = token => Task.Delay(Timeout.Infinite, token);
        coordinator.PushAudio([1, 2]);
        clock.ElapsedMilliseconds = 100;
        var retry = coordinator.DrainAudioForTestAsync();
        Assert.Equal(SpeechCoordinatorState.Connecting, coordinator.State);
        await coordinator.StopAsync();
        await retry.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(SpeechCoordinatorState.Idle, coordinator.State);
        Assert.Empty(failures);
        Assert.Empty(transport.SentAudio);
    }

    [Fact]
    public async Task A_zero_based_reconnect_keeps_the_last_caption_and_stop_ignores_late_frames()
    {
        var transport = new FakeTransport();
        using var subtitles = new SpeechTranscriptService(Options());
        await using var coordinator = new SpeechTranslationCoordinator(transport, subtitles);
        await coordinator.StartAsync(Options());
        transport.Emit(new SpeechTransportEvent(SpeechTransportKind.Caption, 0, "日出", IsFinal: true));
        transport.FailNextSend = true;
        coordinator.PushAudio([1]);
        await WaitUntilAsync(() => transport.ConnectCount == 2 && coordinator.State == SpeechCoordinatorState.Streaming);
        transport.Emit(new SpeechTransportEvent(SpeechTransportKind.Caption, 0, "日落", IsFinal: true));
        await coordinator.StopAsync();
        transport.Emit(new SpeechTransportEvent(SpeechTransportKind.Caption, 1, "迟到", IsFinal: true));
        Assert.Equal(["日出", "日落"], subtitles.Snapshot().Select(line => line.Source));
    }

    [Fact]
    public async Task Usage_after_reconnect_continues_from_the_previous_session()
    {
        var transport = new FakeTransport();
        using var subtitles = new SpeechTranscriptService(Options());
        await using var coordinator = new SpeechTranslationCoordinator(transport, subtitles, SilentTime);
        await coordinator.StartAsync(Options());
        var reported = new List<double>();
        coordinator.UsageObserved += reported.Add;

        transport.Emit(new SpeechTransportEvent(SpeechTransportKind.Usage, Seconds: 3));
        transport.FailNextSend = true;
        coordinator.PushAudio(new byte[1280]);
        await coordinator.DrainAudioForTestAsync();
        await WaitUntilAsync(() => transport.ConnectCount == 2);
        await WaitUntilAsync(() => coordinator.State == SpeechCoordinatorState.Streaming);

        // 新连接的服务端 usage 从 0 重新计；显示值必须是 3 + 1，而不是停在 3。
        transport.Emit(new SpeechTransportEvent(SpeechTransportKind.Usage, Seconds: 1));
        Assert.Equal(4d, reported[^1]);
        // 两条连接各自有最低计费时长，重连只接着累计，不按合并的秒数重新计价。
        Assert.Equal(500, coordinator.SessionBillableChars);
    }

    [Fact]
    public async Task Captions_update_either_side_independently_and_keep_the_final()
    {
        var transport = new FakeTransport();
        var options = Options();
        using var subtitles = new SpeechTranscriptService(options);
        await using var coordinator = new SpeechTranslationCoordinator(transport, subtitles, SilentTime);
        var updates = new List<SpeechTranscriptLine>();
        coordinator.TranscriptUpdated += updates.Add;
        await coordinator.StartAsync(options);
        transport.Emit(new(SpeechTransportKind.Caption, 1, "Spring"));
        transport.Emit(new(SpeechTransportKind.Caption, 1, "Spring", Target: "春"));
        transport.Emit(new(SpeechTransportKind.Caption, 1, "Spring", Target: "春"));
        transport.Emit(new(SpeechTransportKind.Caption, 2, Target: "下一句"));
        transport.Emit(new(SpeechTransportKind.Caption, 1, "Spring.", true, Target: "春天。"));
        transport.Emit(new(SpeechTransportKind.Caption, 1, "Late", Target: "过期"));
        await coordinator.StopAsync();
        Assert.Equal(["", "春", "下一句", "春天。"], updates.Select(l => l.Target));
        Assert.False(subtitles.IsCurrent(updates[1]));
        Assert.Equal(["Spring.", ""], subtitles.Snapshot().Select(l => l.Source));
        Assert.True(subtitles.Snapshot()[0].IsFinal);
    }

    [Theory]
    [InlineData("ja", "ja", true)]
    [InlineData("ja", "zh", false)]
    [InlineData("fr", null, false)]
    [InlineData("zh", null, true)]
    [InlineData("zh", "", false)]
    public async Task Only_a_compatible_gateway_confirmation_allows_live_audio(string requested, string? confirmed, bool allowed)
    {
        var transport = new FakeTransport { ConfirmedTarget = confirmed };
        var options = Options() with { LiveTargetLanguage = requested };
        using var subtitles = new SpeechTranscriptService(options);
        await using var coordinator = new SpeechTranslationCoordinator(transport, subtitles, SilentTime);
        var failures = new List<string>();
        coordinator.Failed += failures.Add;
        await coordinator.StartAsync(options);
        Assert.Equal(allowed ? SpeechCoordinatorState.Streaming : SpeechCoordinatorState.Failed, coordinator.State);
        if (allowed)
        {
            Assert.Empty(failures);
            await coordinator.StopAsync();
            return;
        }
        Assert.Contains("目标语言", Assert.Single(failures));
        Assert.Empty(transport.SentAudio);
    }

    [Fact]
    public async Task Only_explicit_switches_with_a_valid_wait_fence_off_the_old_stream()
    {
        var transport = new FakeTransport();
        var options = Options();
        using var subtitles = new SpeechTranscriptService(options);
        await using var coordinator = new SpeechTranslationCoordinator(transport, subtitles, SilentTime);
        var resumed = new List<LiveResume?>();
        coordinator.LiveResumeChanged += resumed.Add;
        await coordinator.StartAsync(options);
        transport.Emit(new(SpeechTransportKind.SpeechResumed, 2) { StartsNewStream = true });
        transport.Emit(new(SpeechTransportKind.SpeechResumed, 65537) { StartsNewStream = true, SwitchWaitMs = 0 });
        transport.Emit(new(SpeechTransportKind.Caption, 1, "Old.", Target: "尾句。", IsFinal: true));
        transport.Emit(new(SpeechTransportKind.Caption, 65538, "Next.", Target: "下一句。"));
        Assert.Equal([new LiveResume(2), new LiveResume(65537, 0) { StartsNewStream = true }], resumed);
        Assert.Equal(["尾句。", "下一句。"], subtitles.Snapshot().Select(line => line.Target));
        await coordinator.StopAsync();
    }

    [Fact]
    public async Task A_resume_hint_does_not_create_a_line_or_move_the_next_sentence_number()
    {
        var transport = new FakeTransport();
        var options = Options();
        using var subtitles = new SpeechTranscriptService(options);
        await using var coordinator = new SpeechTranslationCoordinator(transport, subtitles, SilentTime);
        var resumed = new List<LiveResume?>();
        coordinator.LiveResumeChanged += resumed.Add;
        await coordinator.StartAsync(options);
        transport.Emit(new(SpeechTransportKind.SpeechResumed, 3) { SwitchWaitMs = 920 });
        Assert.Empty(subtitles.Snapshot());
        transport.Emit(new(SpeechTransportKind.Caption, 3, "Now", Target: "现在", IsAfterGap: true));
        transport.Emit(new(SpeechTransportKind.SpeechResumed, 2));
        await coordinator.StopAsync();
        transport.Emit(new(SpeechTransportKind.SpeechResumed, 4));
        Assert.Equal([new LiveResume(3, 920)], resumed);
        var line = Assert.Single(subtitles.Snapshot());
        Assert.Equal(3, line.SentenceId);
        Assert.True(line.IsAfterGap);
    }

    [Fact]
    public async Task The_next_live_cue_can_start_in_either_language_without_truncating_history()
    {
        var transport = new FakeTransport();
        var options = Options();
        using var subtitles = new SpeechTranscriptService(options);
        await using var coordinator = new SpeechTranslationCoordinator(transport, subtitles, SilentTime);
        var updates = new List<SpeechTranscriptLine>();
        coordinator.TranscriptUpdated += updates.Add;
        await coordinator.StartAsync(options);

        transport.Emit(new(SpeechTransportKind.Caption, 1, "Gate 5. ", Target: "五号门。"));
        var right = new CaptionStart("Gate 5. ".Length, "五号门。".Length);
        transport.Emit(new(SpeechTransportKind.Caption, 1, "Gate 5. ", Target: "五号门。快走", Cue: right));
        transport.Emit(new(SpeechTransportKind.Caption, 1, "Gate 5. Hurry.", true, Target: "五号门。快走。", Cue: right));
        transport.Emit(new(SpeechTransportKind.Caption, 1, "Gate 5. ", Target: "五号门。"));
        await coordinator.StopAsync();

        Assert.Equal(["Gate 5. ", "", "Hurry."], updates.Select(x => x.CurrentSource));
        Assert.Equal(["五号门。", "快走", "快走。"], updates.Select(x => x.CurrentTarget));
        var line = Assert.Single(subtitles.Snapshot());
        Assert.Equal("Gate 5. Hurry.", line.Source);
        Assert.Equal("五号门。快走。", line.Target);
        Assert.True(line.IsFinal);
    }

    [Theory]
    [InlineData(-1, 1)]
    [InlineData(2, 1)]
    [InlineData(3, 9)]
    public void Invalid_offsets_keep_both_full_captions(int source, int target)
    {
        using var subtitles = new SpeechTranscriptService(Options());
        subtitles.SubmitCaption(1, "A🚏 stop", "车站", false, new(source, target));
        var line = Assert.Single(subtitles.Snapshot());
        Assert.Equal("A🚏 stop", line.CurrentSource);
        Assert.Equal("车站", line.CurrentTarget);
    }

    [Fact]
    public async Task Live_audio_wakes_the_sender_without_a_timer_tick_and_stop_waits_for_its_writer()
    {
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var transport = new FakeTransport { HoldFirst = _ => { first.SetResult(); return release.Task; } };
        var options = Options();
        using var subtitles = new SpeechTranscriptService(options);
        await using var coordinator = new SpeechTranslationCoordinator(transport, subtitles, SilentTime);
        await coordinator.StartAsync(options);
        var firstPacket = new byte[1280];
        firstPacket[0] = 1;
        coordinator.PushAudio(firstPacket);
        await first.Task.WaitAsync(TimeSpan.FromSeconds(2));
        coordinator.PushAudio([2, 0]);
        var stop = coordinator.StopAsync();
        Assert.False(stop.IsCompleted);
        Assert.False(transport.StopCalled);
        release.SetResult();
        await stop;
        Assert.Equal([1, 2], transport.SentAudio.Select(block => (int)block[0]));
        Assert.True(transport.StopCalled);
    }

    [Fact]
    public async Task Stop_flushes_the_last_live_audio_before_receiving_the_final_caption()
    {
        var transport = new FakeTransport();
        var options = Options();
        using var subtitles = new SpeechTranscriptService(options);
        await using var coordinator = new SpeechTranslationCoordinator(transport, subtitles, SilentTime);
        await coordinator.StartAsync(options);
        coordinator.PushAudio([4, 2]);
        transport.OnStop = () =>
        {
            Assert.Equal(new byte[] { 4, 2 }, Assert.Single(transport.SentAudio));
            transport.Emit(new(SpeechTransportKind.Caption, 1, "See you.", true, Target: "再见。"));
            transport.Emit(new(SpeechTransportKind.Finished));
        };
        await coordinator.StopAsync();
        transport.Emit(new(SpeechTransportKind.Caption, 2, "Late.", true, Target: "已过期"));
        Assert.Equal("再见。", Assert.Single(subtitles.Snapshot()).Target);
        Assert.False(coordinator.HasUnconfirmedTail);
        Assert.Equal(SpeechCoordinatorState.Idle, coordinator.State);
    }

    [Fact]
    public async Task A_missing_live_finish_preserves_the_draft_and_marks_it_as_unconfirmed()
    {
        var transport = new FakeTransport();
        var options = Options();
        using var subtitles = new SpeechTranscriptService(options);
        await using var coordinator = new SpeechTranslationCoordinator(transport, subtitles, SilentTime);
        await coordinator.StartAsync(options);
        transport.Emit(new(SpeechTransportKind.Caption, 1, "The blue", Target: "蓝色的"));
        await coordinator.StopAsync();
        Assert.True(coordinator.HasUnconfirmedTail);
        Assert.Equal("蓝色的", Assert.Single(subtitles.Snapshot()).Target);
    }

    [Fact]
    public async Task Closing_while_waiting_for_ready_drops_buffered_audio_and_late_events()
    {
        var transport = new FakeTransport { AutoReady = false };
        using var subtitles = new SpeechTranscriptService(Options());
        await using var coordinator = new SpeechTranslationCoordinator(transport, subtitles, SilentTime);
        using var closing = new CancellationTokenSource();
        var failures = new List<string>();
        coordinator.Failed += failures.Add;

        var connecting = coordinator.StartAsync(Options(), closing.Token);
        Assert.Equal(SpeechCoordinatorState.Connecting, coordinator.State);
        coordinator.PushAudio([1, 2]);
        closing.Cancel();
        await connecting.WaitAsync(TimeSpan.FromSeconds(3));
        await coordinator.StopAsync();

        transport.Emit(new(SpeechTransportKind.Ready));
        transport.Emit(new(SpeechTransportKind.Caption, 0, "Late.", Target: "迟到。"));
        transport.Emit(new(SpeechTransportKind.Usage, Seconds: 7));
        Assert.Empty(transport.SentAudio);
        Assert.Empty(subtitles.Snapshot());
        Assert.Empty(failures);
        Assert.Equal(0d, coordinator.SessionSeconds);
        Assert.False(coordinator.HasUnconfirmedTail);
        Assert.Equal(SpeechCoordinatorState.Idle, coordinator.State);
    }

    [Fact]
    public async Task Interrupted_stop_keeps_the_last_usage_and_draft_without_confirming_the_tail()
    {
        var transport = new FakeTransport();
        using var subtitles = new SpeechTranscriptService(Options());
        await using var coordinator = new SpeechTranslationCoordinator(transport, subtitles, SilentTime);
        await coordinator.StartAsync(Options());
        var stops = 0;
        transport.OnStop = () =>
        {
            stops++;
            transport.Emit(new(SpeechTransportKind.Usage, Seconds: 6));
            transport.Emit(new(SpeechTransportKind.Caption, 0, "The harbor", Target: "港口"));
            throw new IOException("The connection closed before confirmation.");
        };

        await coordinator.StopAsync();
        await coordinator.StopAsync();
        transport.Emit(new(SpeechTransportKind.Finished));
        transport.Emit(new(SpeechTransportKind.Usage, Seconds: 9));

        Assert.Equal(1, stops);
        Assert.True(coordinator.HasUnconfirmedTail);
        Assert.Equal(6d, coordinator.SessionSeconds);
        Assert.Equal("港口", Assert.Single(subtitles.Snapshot()).Target);
        Assert.Equal(SpeechCoordinatorState.Idle, coordinator.State);
    }

    [Theory]
    [InlineData(SpeechMode.Standard, 50, 50, "zh", true)]
    [InlineData(SpeechMode.Standard, 50, null, "zh", false)]
    [InlineData(SpeechMode.Standard, 50, 50, null, false)]
    [InlineData(SpeechMode.Live, 50, null, null, true)]
    [InlineData(SpeechMode.Live, 150, null, "zh", false)]
    [InlineData(SpeechMode.Live, 50, 150, "zh", false)]
    [InlineData(SpeechMode.Live, 150, 50, "zh", false)]
    [InlineData(SpeechMode.Live, 150, 150, "zh", true)]
    public async Task Audio_waits_for_the_selected_mode_target_and_account_quote(
        SpeechMode mode, int quote, int? confirmedRate, string? target, bool allowed)
    {
        var transport = new FakeTransport { ConfirmedTarget = target, ConfirmedRate = confirmedRate };
        var options = Options() with { Mode = mode, QuotedCharsPerSecond = quote };
        using var subtitles = new SpeechTranscriptService(options);
        await using var coordinator = new SpeechTranslationCoordinator(transport, subtitles, SilentTime);
        await coordinator.StartAsync(options);
        Assert.Equal(allowed ? SpeechCoordinatorState.Streaming : SpeechCoordinatorState.Failed, coordinator.State);
        if (!allowed)
        {
            Assert.Empty(transport.SentAudio);
            Assert.Equal(0, coordinator.SessionBillableChars);
            return;
        }

        transport.Emit(new(SpeechTransportKind.Usage, Seconds: 10));
        transport.Emit(new(SpeechTransportKind.Usage, Seconds: 4));
        transport.Emit(new(SpeechTransportKind.Usage, Seconds: 10));
        Assert.Equal(10 * quote, coordinator.SessionBillableChars);
        await coordinator.StopAsync();
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (var i = 0; i < 500 && !condition(); i++)
            await Task.Delay(10);
        Assert.True(condition());
    }

    private sealed class FakeTransport : ISpeechTransport
    {
        public bool FailNextSend;
        public int ConnectCount;
        public string? ConnectFailure;
        public Func<CancellationToken, Task>? OnConnect;
        public string? ConfirmedTarget;
        public int? ConfirmedRate;
        public bool StopCalled;
        public Action? OnStop;
        public Func<CancellationToken, Task>? HoldFirst;
        public readonly ConcurrentQueue<byte[]> SentAudio = new();
        public bool AutoReady = true;

        public event Action<SpeechTransportEvent>? Received;

        public void Emit(SpeechTransportEvent e) => Received?.Invoke(e);

        public Task ConnectAsync(SpeechSessionOptions options, CancellationToken ct = default)
        {
            ConnectCount++;
            if (OnConnect is not null) return OnConnect(ct);
            if (ConnectFailure is not null) throw new InvalidOperationException(ConnectFailure);
            if (AutoReady) Emit(new SpeechTransportEvent(SpeechTransportKind.Ready, TargetLanguage: ConfirmedTarget, CharsPerSecond: ConfirmedRate));
            return Task.CompletedTask;
        }

        public Task SendAudioAsync(ReadOnlyMemory<byte> pcm, CancellationToken ct = default)
        {
            if (FailNextSend)
            {
                FailNextSend = false;
                throw new WebSocketException();
            }
            SentAudio.Enqueue(pcm.ToArray());
            return SentAudio.Count == 1 && HoldFirst is not null ? HoldFirst(ct) : Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken ct = default)
        {
            StopCalled = true;
            OnStop?.Invoke();
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
