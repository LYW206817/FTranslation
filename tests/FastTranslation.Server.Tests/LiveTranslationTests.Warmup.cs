using System.Net;
using System.Net.WebSockets;
using FastTranslation.Server.Domain;
using FastTranslation.Server.Gateway;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;

namespace FastTranslation.Server.Tests;

public sealed partial class LiveTranslationSwitchTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_stall_prepares_only_in_the_last_200_ms_without_advancing_recovery(bool progress)
    {
        var policy = new LiveSwitchPolicy();
        var audio = new LiveAudioBreak();
        var voice = Tone(0, 6100);
        audio.Observe(voice);
        policy.SpeechStarted(audio);
        for (var i = 1; i <= 200; i++)
        {
            audio.Observe(voice.AsSpan(0, 1280));
            if (progress && i == 196) policy.Progress(audio);
            Assert.Equal(!progress && i == 200, policy.ShouldSwitch(audio, true));
            Assert.Equal(i == 195 || (!progress && i is > 195 and < 200),
                policy.ShouldPrepare(audio, true, i > 195));
        }
        Assert.Equal(!progress, policy.HasRetriedStall);
    }

    [Fact]
    public async Task An_idle_client_expires_the_transport_without_preventing_a_later_cutAsync()
    {
        var factory = await FreshFactoryAsync();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Free);
        using var socket = await OpenSwitchAsync(factory, http, 20);
        using var old = factory.UpstreamSocket;
        using var next = AttachNext(factory);
        var expired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        factory.OnPrepare = ct => ct.Register(() => expired.TrySetResult());
        await PrepareCutAsync(socket, old);
        await expired.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, factory.Connections);
        await SwitchAndForwardAsync(socket, old, next);
        await ReceiveAsync(socket, "speechResumed");
        await old.SendTextAsync(FinishedStream);
        await FinishLiveAsync(socket, next, 11);
        Assert.Equal(2, factory.Connections);
        Assert.Equal(220, await BilledCharsAsync(http));
    }

    [Fact]
    public async Task Only_the_transport_is_prepared_during_an_abrupt_gapAsync()
    {
        var factory = await FreshFactoryAsync();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Free);
        using var socket = await OpenSwitchAsync(factory, http, 20);
        using var old = factory.UpstreamSocket;
        using var next = AttachNext(factory);
        var attempts = 0;
        factory.OnPrepare = _ => Interlocked.Increment(ref attempts);

        await PrepareCutAsync(socket, old);
        await ForwardAsync(socket, old, new byte[1280]);
        Assert.Equal(1, Volatile.Read(ref attempts));
        Assert.Equal(1, factory.Connections);
        Assert.Equal(0, await BilledCharsAsync(http));
        await SwitchAndForwardAsync(socket, old, next);
        await ReceiveAsync(socket, "speechResumed");
        await old.SendTextAsync(FinishedStream);
        await next.SendTextAsync("""{"type":"conversation.item.input_audio_transcription.delta","item_id":"s","delta":"New"}""");
        Assert.Equal("New", (await ReceiveAsync(socket, "caption")).String("text"));
        // 两段都有字幕但都无回执，按实际音频 10.2 + 1.04 秒合并兜底。
        await FinishLiveAsync(socket, next, 12);
        Assert.Equal(2, factory.Connections);
        Assert.Equal(240, await BilledCharsAsync(http));
    }

    [Fact]
    public async Task A_failed_network_preparation_does_not_block_a_confirmed_cutAsync()
    {
        var factory = await FreshFactoryAsync();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Free);
        using var socket = await OpenSwitchAsync(factory, http, 20);
        using var old = factory.UpstreamSocket;
        using var next = AttachNext(factory);
        var attempts = 0;
        factory.OnPrepare = _ =>
        {
            attempts++;
            throw new WebSocketException();
        };
        await PrepareCutAsync(socket, old);
        await SwitchAndForwardAsync(socket, old, next);
        await ReceiveAsync(socket, "speechResumed");
        await old.SendTextAsync(FinishedStream);
        // 新连接确认结束但没有字幕和用量，不能增加计费。
        await FinishLiveAsync(socket, next, 11);
        Assert.Equal(1, attempts);
        Assert.Equal(2, factory.Connections);
        Assert.Equal(220, await BilledCharsAsync(http));
    }

    [Fact]
    public async Task An_unconfirmed_model_after_session_created_keeps_buffered_audio_on_the_original_linkAsync()
    {
        var factory = await FreshFactoryAsync();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Free);
        using var socket = await OpenSwitchAsync(factory, http, 20);
        using var old = factory.UpstreamSocket;
        using var next = AttachNext(factory);
        await PrepareCutAsync(socket, old);
        var bytes = Tone(0, 5210)[..1280];
        await socket.SendBinaryAsync(bytes);
        await ReceiveAsync(next, "session.update");
        await next.SendTextAsync("""{"type":"session.created"}""");
        next.Abort();
        Assert.Equal(bytes, (await ReceiveAsync(old, "input_audio_buffer.append")).GetProperty("audio").GetBytesFromBase64());
        Assert.Equal(bytes, await ForwardAsync(socket, old, bytes));
        await FinishLiveAsync(socket, old, 11);
        Assert.Equal(220, await BilledCharsAsync(http));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Prepared_transport_has_no_upgrade_or_auth_before_confirmationAsync(bool confirm)
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var upgrade = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var host = CreateLocalUpgradeProbe(connected, upgrade);
        await host.StartAsync(stop.Token);
        var address = new UriBuilder(host.Urls.Single()) { Scheme = "ws" }.Uri;
        var client = new LiveTranslationConnector().ConnectAsync(address, "test-only", allowed.Task, stop.Token);
        await connected.Task.WaitAsync(stop.Token);
        // 让服务器有机会接收请求，避免只在刚完成 TCP 握手时读取一次就误判成功。
        await Assert.ThrowsAsync<TimeoutException>(() => upgrade.Task.WaitAsync(TimeSpan.FromMilliseconds(120)));
        if (!confirm)
        {
            await stop.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.False(upgrade.Task.IsCompleted);
            return;
        }
        allowed.SetResult();
        using var socket = await client;
        Assert.Equal("Bearer test-only", await upgrade.Task.WaitAsync(stop.Token));
        await socket.SendAsync("x"u8.ToArray(), WebSocketMessageType.Text, true, stop.Token);
        var response = new byte[1];
        var read = await socket.ReceiveAsync(response, stop.Token);
        Assert.True(read.EndOfMessage);
        Assert.Equal(1, read.Count);
        Assert.Equal((byte)'x', response[0]);
    }

    private static WebApplication CreateLocalUpgradeProbe(TaskCompletionSource connected, TaskCompletionSource<string> upgrade)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        ConnectionDelegate ObserveConnection(ConnectionDelegate next) => connection =>
        {
            connected.TrySetResult();
            return next(connection);
        };
        builder.WebHost.ConfigureKestrel(server =>
            server.Listen(IPAddress.Loopback, 0, listen => listen.Use(ObserveConnection)));
        var app = builder.Build();
        app.UseWebSockets();
        app.Run(async context =>
        {
            upgrade.TrySetResult(context.Request.Headers.Authorization.ToString());
            using var socket = await context.WebSockets.AcceptWebSocketAsync();
            var data = new byte[1];
            var read = await socket.ReceiveAsync(data, context.RequestAborted);
            await socket.SendAsync(data.AsMemory(0, read.Count), read.MessageType, read.EndOfMessage, context.RequestAborted);
        });
        return app;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Abandoned_preparation_does_not_open_a_model_or_charge_a_segmentAsync(bool stop)
    {
        var factory = await FreshFactoryAsync();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Free);
        using var socket = await OpenSwitchAsync(factory, http, 20);
        using var old = factory.UpstreamSocket;
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        factory.OnPrepare = ct => ct.Register(() => cancelled.TrySetResult());
        await PrepareCutAsync(socket, old);
        if (!stop)
        {
            await ForwardAsync(socket, old, new byte[32000]);
            await ForwardAsync(socket, old, new byte[32000]);
            await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(2));
            await ForwardAsync(socket, old, Tone(0, 5100)[..1280]);
        }
        await FinishLiveAsync(socket, old, stop ? 11 : 13);
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(1, factory.Connections);
        Assert.Equal(stop ? 220 : 260, await BilledCharsAsync(http));
    }
}
