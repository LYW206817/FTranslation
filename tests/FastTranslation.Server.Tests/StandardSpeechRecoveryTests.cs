using System.Diagnostics;
using System.Net;
using System.Net.WebSockets;
using System.Text.Json;
using FastTranslation.Server.Domain;
using Xunit;

namespace FastTranslation.Server.Tests;

public sealed partial class LiveTranslationTests
{
    [Fact]
    public async Task Standard_recovery_after_two_timeouts_repairs_only_missing_text_without_blocking_new_captions()
    {
        using var factory = new LiveFactory(withCheckout: true);
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Standard);
        using var model = factory.StandardSocket;
        using var socket = await OpenStandardAsync(factory, http, model);
        await SendSpeechSampleAsync(socket, model);
        const string good = "Wait at the station.", missing = " Check the map.", rest = " Walk east.";
        await DraftAsync(socket, model, good);
        await DraftAsync(socket, model, good + " Check");
        await CaptionAsync(socket, 1, good + " Check", "translated", false);
        await AdvanceAudioAsync(socket, model);

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var timeouts = new List<long>();
        factory.Upstream.BeforeReplyAsync = async (_, ct) =>
        {
            if (factory.Upstream.Calls.Count is 2 or 3)
            {
                var watch = Stopwatch.StartNew();
                try { await Task.Delay(1800, ct); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    timeouts.Add(watch.ElapsedMilliseconds);
                    throw;
                }
            }
            else if (factory.Upstream.Calls.Count == 4)
            {
                started.SetResult();
                await release.Task.WaitAsync(ct);
                await Task.Delay(1700, ct); // 补译超过常规 1.5 秒预算，仍可完成。
            }
        };
        await VerifyLateRecoveryAsync(socket, model, good, missing, rest, started, release, timeouts);
        Assert.Equal([good, missing.Trim(), (missing + rest).Trim(), (missing + rest).Trim(), "Another day."],
            factory.Upstream.Calls.Select(call => ReadPhrase(call.Body)));
        await FinishPreviewSessionAsync(socket, model);
        Assert.Equal(400, (await UsageAsync(http)).UsedMonthlyChars);
    }

    private static async Task VerifyLateRecoveryAsync(WebSocket socket,
        WebSocket model, string good, string missing, string rest, TaskCompletionSource started,
        TaskCompletionSource release, List<long> timeouts)
    {
        var text = good + missing + rest;
        await DraftAsync(socket, model, good + missing + " Walk", "translated");
        await DraftAsync(socket, model, text, "translated");
        await model.SendTextAsync(RecognitionFrame(text, true));
        await CaptionAsync(socket, 1, text, "translated", false);
        try
        {
            var progress = await socket.ReceiveTextAsync().WaitAsync(TimeSpan.FromSeconds(6));
            Console.WriteLine($"Canceled by client deadline (ms): {string.Join(", ", timeouts)}");
            Assert.Equal(2, timeouts.Count);
            Assert.Equal("usage", JsonSerializer.Deserialize<JsonElement>(progress).GetProperty("type").GetString());
            await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
            await model.SendTextAsync(RecognitionFrame(text, true));
            await model.SendTextAsync(RecoveryFrame(2, "Another day."));
            await CaptionAsync(socket, 2, "Another day.", "", false);
            await CaptionAsync(socket, 2, "Another day.", "translated", true);
        }
        finally { release.TrySetResult(); }
        var fixedLine = await CaptionAsync(socket, 1, text, "translatedtranslated", true);
        Assert.True(fixedLine.GetProperty("recovered").GetBoolean());
        Assert.Equal(good.Length, fixedLine.GetProperty("sourceStart").GetInt32());
        Assert.Equal("translated".Length, fixedLine.GetProperty("targetStart").GetInt32());
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, 1)]
    [InlineData(HttpStatusCode.Unauthorized, 1)]
    [InlineData(HttpStatusCode.TooManyRequests, 1)]
    [InlineData(HttpStatusCode.ServiceUnavailable, 2)]
    [InlineData(HttpStatusCode.OK, 2)]
    public async Task Standard_recovery_bounds_transient_failures_and_skips_rejections(HttpStatusCode status, int calls)
    {
        var factory = await FreshFactoryAsync();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Light);
        using var model = factory.StandardSocket;
        using var socket = await OpenStandardAsync(factory, http, model);
        factory.Upstream.Responder = (_, _) => StubUpstreamHandler.Json("{}", status);
        await model.SendTextAsync(RecoveryFrame(1, "Rain is coming."));
        await CaptionAsync(socket, 1, "Rain is coming.", "", false);
        await CaptionAsync(socket, 1, "Rain is coming.", "", true);
        await FinishPreviewSessionAsync(socket, model);
        Assert.Equal(calls, factory.Upstream.Calls.Count);
    }

    [Fact]
    public async Task Standard_recovery_never_queues_more_or_holds_up_stop_and_reopen()
    {
        using var factory = new LiveFactory();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Light);
        using var model = factory.StandardSocket;
        using var socket = await OpenStandardAsync(factory, http, model);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        factory.Upstream.BeforeReplyAsync = async (_, ct) =>
        {
            if (factory.Upstream.Calls.Count != 2) return;
            entered.SetResult();
            using var registration = ct.Register(() => canceled.TrySetResult());
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
        };
        factory.Upstream.Responder = (_, _) => StubUpstreamHandler.Json("{}", HttpStatusCode.BadGateway);
        const string old = "We had a long trip.", next = "Here comes the train.";
        await model.SendTextAsync(RecoveryFrame(1, old));
        await CaptionAsync(socket, 1, old, "", false);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(4));
        await model.SendTextAsync(RecoveryFrame(2, next));
        await CaptionAsync(socket, 2, next, "", false);
        await CaptionAsync(socket, 2, next, "", true);
        await socket.SendTextAsync("""{"type":"stop"}""");
        await ReadStandardActionAsync(model, "finish-task");
        await model.SendTextAsync("""{"header":{"event":"task-finished"}}""");
        await canceled.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await CaptionAsync(socket, 1, old, "", true);
        await ReceiveAsync(socket, "finished");
        Assert.Equal(3, factory.Upstream.Calls.Count);
        factory.Upstream.Reset();
        factory.PrepareNextStandardSession();
        using var model2 = factory.StandardSocket;
        using var socket2 = await OpenStandardAsync(factory, http, model2);
        await model2.SendTextAsync(RecoveryFrame(1, next));
        await CaptionAsync(socket2, 1, next, "", false);
        await CaptionAsync(socket2, 1, next, "translated", true);
        await FinishPreviewSessionAsync(socket2, model2);
    }

    [Fact]
    public async Task Standard_recovery_caps_requests_per_connection()
    {
        using var factory = new LiveFactory();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Light);
        using var model = factory.StandardSocket;
        using var socket = await OpenStandardAsync(factory, http, model);
        factory.Upstream.Responder = (_, _) => StubUpstreamHandler.Json("{}", HttpStatusCode.BadGateway);
        for (int id = 1; id <= 5; id++)
        {
            string text = $"Open door {id}.";
            await model.SendTextAsync(RecoveryFrame(id, text));
            await CaptionAsync(socket, id, text, "", false);
            await CaptionAsync(socket, id, text, "", true);
        }
        await FinishPreviewSessionAsync(socket, model);
        Assert.Equal(5 + 3, factory.Upstream.Calls.Count);
    }

    private static string RecoveryFrame(int id, string source) => JsonSerializer.Serialize(new
    {
        header = new { @event = "result-generated" },
        payload = new { output = new { sentence = new { sentence_id = id, text = source, sentence_end = true } } }
    });
}
