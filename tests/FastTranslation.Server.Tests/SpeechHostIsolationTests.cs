using FastTranslation.Server.Domain;
using Xunit;

namespace FastTranslation.Server.Tests;

public sealed class SpeechHostIsolationTests(LiveTranslationTestBase.SpeechHost fixture)
    : LiveTranslationTestBase(fixture)
{
    [Fact]
    public async Task Reuse_waits_for_the_previous_websocket_and_resets_its_transport()
    {
        var first = await FreshFactoryAsync();
        using var account = await SpeechEndpointTests.SignedInAsync(first, PlanTier.Free);
        using var firstUpstream = first.UpstreamSocket;
        using var socket = await ReadyAsync(first, account);
        first.Upstream.Responder = (_, _) => throw new InvalidOperationException();
        first.OnPrepare = _ => throw new InvalidOperationException();
        var pending = FreshFactoryAsync();
        Assert.False(pending.IsCompleted);
        await FinishLiveAsync(socket, firstUpstream, 0);

        var next = await pending;
        Assert.Same(first, next);
        Assert.NotSame(firstUpstream, next.UpstreamSocket);
        Assert.Null(next.OnPrepare);
        Assert.Null(next.Upstream.Responder);
        Assert.Empty(next.Upstream.Calls);
        Assert.Equal(0, next.Connections);
        using var other = await SpeechEndpointTests.SignedInAsync(next, PlanTier.Free);
        Assert.NotEqual(account.DefaultRequestHeaders.Authorization, other.DefaultRequestHeaders.Authorization);
        using var second = await ReadyAsync(next, other);
        await FinishLiveAsync(second, next.UpstreamSocket, 0);
    }
}
