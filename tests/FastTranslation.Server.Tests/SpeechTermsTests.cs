using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FastTranslation.Server.Api;
using FastTranslation.Server.Domain;
using FastTranslation.Server.Storage;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace FastTranslation.Server.Tests;

public sealed partial class LiveTranslationTests
{
    [Theory]
    [InlineData(PlanTier.Light)]
    [InlineData(PlanTier.Standard)]
    [InlineData(PlanTier.Max)]
    public async Task Existing_members_keep_history_and_pay_the_same_mode_rates_for_new_sessions(PlanTier tier)
    {
        using var factory = new LiveFactory(withCheckout: true);
        using var http = await SpeechEndpointTests.SignedInAsync(factory, tier);
        var account = await http.GetFromJsonAsync<AccountDto>("/api/v1/account/me");
        var store = factory.Services.GetRequiredService<AccountStore>();
        var device = Assert.Single(store.ListDevices(account!.Id));
        var now = factory.Services.GetRequiredService<ServerDatabase>().NowUnix;
        Assert.True(store.RecordUsage(account.Id, device.Id, 317, "test-history", 0, 0, 0, now, "speech_paid"));
        var before = await UsageAsync(http);
        Assert.Equal(317, before.UsedMonthlyChars);
        Assert.Equal(50, before.StandardSpeechCharsPerSecond);
        Assert.Equal(150, before.LiveSpeechCharsPerSecond);
        using var unsupported = await http.GetAsync(Path);
        Assert.Equal(HttpStatusCode.Conflict, unsupported.StatusCode);
        Assert.Equal(317, (await UsageAsync(http)).UsedMonthlyChars);

        http.DefaultRequestHeaders.Add("X-FT-Speech-Terms", "2");
        await CompleteStandardSessionAsync(factory, http);
        Assert.Equal(817, (await UsageAsync(http)).UsedMonthlyChars);
        await CompleteBillableSessionAsync(factory, http, seconds: 10, expectedRate: 150);
        var after = await UsageAsync(http);
        Assert.Equal(2_317, after.UsedMonthlyChars);
        Assert.Equal(before.RemainingMonthlyChars - 2_000, after.RemainingMonthlyChars);
        Assert.Equal(before.PeriodStart, after.PeriodStart);
        Assert.Null(after.RemainingDailyChars);
    }

    [Fact]
    public async Task A_live_session_keeps_its_opening_rate_when_membership_expires()
    {
        using var factory = new LiveFactory(withCheckout: true);
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Light);
        http.DefaultRequestHeaders.Add("X-FT-Speech-Terms", "2");
        var account = await http.GetFromJsonAsync<AccountDto>("/api/v1/account/me");
        var store = factory.Services.GetRequiredService<AccountStore>();
        using var model = factory.UpstreamSocket;
        using var socket = await ReadyAsync(factory, http, expectedRate: 150);
        await socket.SendBinaryAsync(new byte[32000]);
        await ReceiveAsync(model, "input_audio_buffer.append");

        var now = factory.Services.GetRequiredService<ServerDatabase>().NowUnix;
        Assert.True(store.SetPlan(account!.Id, PlanTier.Light, now - 1));
        Assert.Equal(50, (await UsageAsync(http)).LiveSpeechCharsPerSecond);
        await model.SendTextAsync(JsonSerializer.Serialize(new
        {
            type = "response.done",
            response = new { usage = new { input_tokens_details = new { audio_tokens = 70 }, output_tokens = 10 } }
        }));
        Assert.Equal(10, (await ReceiveAsync(socket, "usage")).GetProperty("seconds").GetInt32());
        await socket.SendTextAsync("""{"type":"stop"}""");
        await ReceiveAsync(model, "session.finish");
        await model.SendTextAsync("""{"type":"session.finished"}""");
        await ReceiveAsync(socket, "finished");
        Assert.Equal(1_500, Assert.Single(store.ReadUsageBySource(0), row => row.Source == "speech_paid").Chars);
    }
}
