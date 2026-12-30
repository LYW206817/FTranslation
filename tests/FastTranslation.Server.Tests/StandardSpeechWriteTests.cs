using System.Net.WebSockets;
using FastTranslation.Server.Domain;
using FastTranslation.Server.Gateway;
using FastTranslation.Server.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace FastTranslation.Server.Tests;

/// <summary>在真实中继与隔离账本之间阻塞一次上行，模拟识别模型停止接收音频后发出终止事件。</summary>
public sealed class StandardSpeechWriteTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Standard_end_interrupts_a_blocked_audio_or_finish_write(bool finish)
    {
        var path = Path.Combine(Path.GetTempPath(), "ft-server-tests", $"{Guid.NewGuid():N}.db");
        var database = new ServerDatabase(path);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var (client, relay) = FakeWebSocket.CreatePair();
        var (model, server) = FakeWebSocket.CreatePair();
        using var blocked = new BlockedWrite(server);
        var released = 0;
        var done = RelayAsync(database, relay, blocked, () => released++, stop.Token);
        try
        {
            await client.SendTextAsync("""{"type":"start","sampleRate":16000,"targetLanguage":"zh"}""");
            await model.ReceiveTextAsync().WaitAsync(stop.Token);
            await client.SendBinaryAsync(new byte[32000]);
            await model.ReceiveAsync(new ArraySegment<byte>(new byte[32000]), stop.Token);
            if (finish) await client.SendTextAsync("""{"type":"stop"}""");
            else await client.SendBinaryAsync(new byte[32000]);
            await blocked.Started.Task.WaitAsync(stop.Token);
            await model.SendTextAsync("""{"header":{"event":"task-failed"}}""");
            var settlement = await done.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(1, released);
            Assert.Equal(20, settlement.QuotaChars);
            Assert.True(blocked.Interrupted);
        }
        finally
        {
            await stop.CancelAsync();
            client.Abort();
            model.Abort();
            await done.WaitAsync(TimeSpan.FromSeconds(5));
            TestDatabase.Cleanup(path);
        }
    }

    private static Task<SpeechRelayResult> RelayAsync(ServerDatabase database, WebSocket client, WebSocket upstream,
        Action release, CancellationToken cancellationToken)
    {
        database.Initialize();
        var store = new AccountStore(database);
        var user = store.CreateUser("pending@example.com", "hash", PlanTier.Standard).Id;
        var device = store.RegisterDevice(user, "fp-relay", "test-pc").Device!.Id;
        var options = new SpeechOptions { Enabled = true, MinSeconds = 1, QuotaCharsPerSecond = 20 };
        var gateway = new DashScopeSpeechGateway(options, "test-key", _ => Task.FromResult(upstream));
        var translation = new StandardSpeechTranslation(new DashScopeGateway(new GatewayOptions()), store, database,
            user, device, GatewayBuckets.FreeSpeech, NullLogger<StandardSpeechTranslation>.Instance);
        return gateway.RelayAsync(client, user, device, store, database, 60, null, GatewayBuckets.FreeSpeech,
            translation, release, cancellationToken);
    }

    private sealed class BlockedWrite(WebSocket inner) : WebSocket
    {
        private int _sent;
        internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool Interrupted { get; private set; }
        public override WebSocketState State => inner.State;
        public override WebSocketCloseStatus? CloseStatus => inner.CloseStatus;
        public override string? CloseStatusDescription => inner.CloseStatusDescription;
        public override string? SubProtocol => inner.SubProtocol;
        public override void Abort() => inner.Abort();
        public override void Dispose() => inner.Dispose();
        public override Task CloseAsync(WebSocketCloseStatus status, string? description, CancellationToken ct) =>
            inner.CloseAsync(status, description, ct);
        public override Task CloseOutputAsync(WebSocketCloseStatus status, string? description, CancellationToken ct) =>
            inner.CloseOutputAsync(status, description, ct);
        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken ct) =>
            inner.ReceiveAsync(buffer, ct);

        public override async Task SendAsync(ArraySegment<byte> data, WebSocketMessageType type, bool end, CancellationToken ct)
        {
            // 放行 run-task 和第一秒音频，第三次写入仅在取消后返回。
            if (++_sent < 3)
            {
                await inner.SendAsync(data, type, end, ct);
                return;
            }
            Started.TrySetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, ct); }
            finally { Interrupted = ct.IsCancellationRequested; }
        }
    }
}
