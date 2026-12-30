using System.Net.WebSockets;
using FastTranslation.Server.Domain;
using Xunit;

namespace FastTranslation.Server.Tests;

public sealed partial class LiveTranslationSwitchTests
{
    [Theory]
    [InlineData(30, 0)]
    [InlineData(40, 1)]
    [InlineData(70, 1)]
    public async Task One_quiet_packet_prepares_only_the_network_and_never_moves_speechAsync(int silenceMs, int expected)
    {
        var factory = await FreshFactoryAsync();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Free);
        using var client = await OpenSwitchAsync(factory, http, 20);
        using var model = factory.UpstreamSocket;
        var preparations = 0;
        factory.OnPrepare = _ => Interlocked.Increment(ref preparations);
        await PrepareCutAsync(client, model, silenceMs);
        Assert.Equal(expected, Volatile.Read(ref preparations));
        var voice = Tone(0, 5300)[..1280];
        Assert.Equal(voice, await ForwardAsync(client, model, voice));
        await ForwardAsync(client, model, new byte[1280]);
        Assert.Equal(voice, await ForwardAsync(client, model, voice));
        Assert.Equal(1, factory.Connections);
        Assert.Equal(1, Volatile.Read(ref preparations));
        await FinishLiveAsync(client, model, 11);
        Assert.Equal(220, await BilledCharsAsync(http));
    }

    [Fact]
    public async Task Slow_cancellation_of_an_unused_preparation_does_not_block_the_original_streamAsync()
    {
        var factory = await FreshFactoryAsync();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Free);
        using var client = await OpenSwitchAsync(factory, http, 20);
        using var model = factory.UpstreamSocket;
        var (canceling, release) = HoldCancellation(factory);
        try
        {
            await PrepareCutAsync(client, model);
            await ForwardAsync(client, model, SoftRise(40));
            await canceling.WaitAsync(TimeSpan.FromSeconds(3));
            // 保持旧链开口，不返回新字幕。上一笔取消未完成时，新音频仍须逐包到达。
            for (var i = 0; i < 30; i++)
            {
                var voice = Tone(0, 4000 + i * 100)[..1280];
                Assert.Equal(voice, await ForwardAsync(client, model, voice));
            }
            Assert.Equal(1, factory.Connections);
            await FinishLiveAsync(client, model, 12);
        }
        finally { release.TrySetResult(); }
        Assert.Equal(240, await BilledCharsAsync(http));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_cut_during_cancellation_preserves_pending_audio_without_a_third_socketAsync(bool stop)
    {
        var factory = await FreshFactoryAsync();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Free);
        using var client = await OpenSwitchAsync(factory, http, 20);
        using var old = factory.UpstreamSocket;
        using var next = AttachNext(factory);
        var (canceling, release) = HoldCancellation(factory);
        var first = Tone(0, 4100)[..1280];
        var second = Tone(0, 5400)[..1280];
        try
        {
            await PrepareCutAsync(client, old, 40);
            await ForwardAsync(client, old, first);
            await canceling.WaitAsync(TimeSpan.FromSeconds(3));
            await ForwardAsync(client, old, new byte[80 * 32]);
            await client.SendBinaryAsync(first);
            await client.SendBinaryAsync(second);
            await old.SendTextAsync("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"s","transcript":"Old."}""");
            await CaptionAsync(client, 1, "Old.", "", false);
            Assert.Equal(1, factory.Connections);
            if (stop) await client.SendTextAsync(StopStream);
            else release.TrySetResult();
            await VerifyPendingAsync(client, old, next, first, second, stop);
        }
        finally { release.TrySetResult(); }
        Assert.Equal(stop ? 1 : 2, factory.Connections);
        Assert.Equal(220, await BilledCharsAsync(http));
    }

    private static async Task VerifyPendingAsync(WebSocket client, WebSocket old, WebSocket next,
        byte[] first, byte[] second, bool stop)
    {
        if (!stop)
        {
            await ReceiveAsync(next, "session.update");
            await next.SendTextAsync(Updated);
            await ReceiveAsync(client, "speechResumed");
        }
        var destination = stop ? old : next;
        await AssertFallbackPacketAsync(destination, first, stop);
        Assert.Equal(second, (await ReceiveAsync(destination, "input_audio_buffer.append")).GetProperty("audio").GetBytesFromBase64());
        await ReceiveAsync(old, "session.finish");
        await old.SendTextAsync(FinishedStream);
        if (!stop) await FinishLiveAsync(client, next, 11);
        else
        {
            Assert.Equal(11, (await ReceiveAsync(client, "usage")).GetProperty("seconds").GetInt32());
            await ReceiveAsync(client, "finished");
        }
    }

    private static (Task Canceling, TaskCompletionSource Release) HoldCancellation(LiveFactory factory)
    {
        var canceling = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        factory.AfterPreparationCanceledAsync = () =>
        {
            canceling.TrySetResult();
            return release.Task;
        };
        return (canceling.Task, release);
    }

    private static async Task AssertFallbackPacketAsync(WebSocket destination, byte[] packet, bool stop)
    {
        var read = ReceiveAsync(destination, "input_audio_buffer.append");
        // 主动结束无需等待握手到期。自然到期则只留少量调度余量。
        var forwarded = await read.WaitAsync(TimeSpan.FromSeconds(stop ? 1 : 3.5));
        Assert.Equal(packet, forwarded.GetProperty("audio").GetBytesFromBase64());
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task Slow_preparation_cleanup_cannot_extend_setup_or_hold_stopAsync(bool stop, bool afterUpgrade)
    {
        var factory = await FreshFactoryAsync();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Free);
        using var client = await OpenSwitchAsync(factory, http, 20);
        using var old = factory.UpstreamSocket;
        var (canceling, release) = HoldCancellation(factory);
        var activated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (model, late) = FakeWebSocket.CreatePair();
        using var peer = model;
        if (afterUpgrade) factory.OnSwitch = async _ =>
        {
            activated.TrySetResult();
            await release.Task;
            return late;
        };
        try
        {
            await PrepareCutAsync(client, old);
            if (!afterUpgrade) await canceling.WaitAsync(TimeSpan.FromSeconds(5));
            var packet = Tone(0, 6400)[..1280];
            await client.SendBinaryAsync(packet);
            if (afterUpgrade) await activated.Task.WaitAsync(TimeSpan.FromSeconds(3));
            if (stop) await client.SendTextAsync(StopStream);
            await AssertFallbackPacketAsync(old, packet, stop);
            if (!stop) await client.SendTextAsync(StopStream);
            await ReceiveAsync(old, "session.finish");
            await old.SendTextAsync(FinishedStream);
            Assert.Equal(11, (await ReceiveAsync(client, "usage")).GetProperty("seconds").GetInt32());
            await ReceiveAsync(client, "finished");
            Assert.Equal(afterUpgrade ? 2 : 1, factory.Connections);
            Assert.Equal(220, await BilledCharsAsync(http));
        }
        finally
        {
            release.TrySetResult();
            if (!afterUpgrade) late.Dispose();
        }
        if (afterUpgrade)
            await Assert.ThrowsAsync<WebSocketException>(() => late.ReceiveTextAsync().WaitAsync(TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public async Task A_model_that_has_not_responded_does_not_hold_the_first_second_of_audioAsync()
    {
        var factory = await FreshFactoryAsync();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Free);
        using var client = await OpenSwitchAsync(factory, http, 20);
        using var model = factory.UpstreamSocket;
        var voice = Tone(0, 5500);
        for (var i = 0; i < 30; i++)
        {
            var packet = voice.AsSpan(i % 25 * 1280, 1280).ToArray();
            Assert.Equal(packet, await ForwardAsync(client, model, packet));
        }
        Assert.Equal(1, factory.Connections);
        await FinishLiveAsync(client, model, 0);
        Assert.Equal(0, await BilledCharsAsync(http));
    }
}
