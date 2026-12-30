using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using FastTranslation.Server.Domain;
using Xunit;

namespace FastTranslation.Server.Tests;

public sealed partial class LiveTranslationTests
{
    [Theory]
    [InlineData("{")]
    [InlineData("""{"header":{"event":"task-finished"}}""")]
    [InlineData("""{"header":{"event":"task-failed"}}""")]
    public async Task Standard_early_upstream_end_settles_without_any_more_client_frames(string terminal)
    {
        var factory = await FreshFactoryAsync();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Standard);
        using var model = factory.StandardSocket;
        using var socket = await OpenStandardAsync(factory, http, model);
        await SendSpeechSampleAsync(socket, model);
        await model.SendTextAsync(terminal);

        // 客户端保持安静，既不继续送音也不发 stop。上游结束就应主动结算、释放账号并且不伪造 finished。
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var events = new List<string>();
        var buffer = new byte[4096];
        var billed = 0;
        while (true)
        {
            var frame = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), deadline.Token);
            if (frame.MessageType == WebSocketMessageType.Close) break;
            Assert.True(frame.EndOfMessage);
            var payload = JsonSerializer.Deserialize<JsonElement>(Encoding.UTF8.GetString(buffer, 0, frame.Count));
            var type = payload.GetProperty("type").GetString()!;
            events.Add(type);
            if (type == "usage") billed = payload.GetProperty("seconds").GetInt32();
            if (type == "error") Assert.Equal("recognition_failed", payload.GetProperty("code").GetString());
        }
        Assert.Equal(["error", "usage"], events.Order());
        Assert.True(billed > 0);
        Assert.Equal(billed * 20, (await UsageAsync(http)).UsedMonthlyChars);
        await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", deadline.Token);

        factory.PrepareNextStandardSession();
        using var next = factory.StandardSocket;
        using var reopened = await OpenStandardAsync(factory, http, next);
        await FinishPreviewSessionAsync(reopened, next);
    }
}
