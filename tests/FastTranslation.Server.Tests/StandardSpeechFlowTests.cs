using System.Net;
using System.Net.WebSockets;
using System.Text.Json;
using FastTranslation.Server.Domain;
using Xunit;

namespace FastTranslation.Server.Tests;

public sealed partial class LiveTranslationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Standard_flow_forwards_next_source_while_previous_translation_is_blockedAsync(bool preview)
    {
        var factory = await FreshFactoryAsync();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Standard);
        using var model = factory.StandardSocket;
        using var socket = await OpenStandardAsync(factory, http, model);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        factory.Upstream.BeforeReplyAsync = async (_, ct) =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(ct);
        };
        const string first = "Turn left at the station.", second = "The next train is here.";
        if (preview)
        {
            await DraftAsync(socket, model, first);
            await DraftAsync(socket, model, first + " Wait");
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        await model.SendTextAsync(RecoveryFrame(1, first));
        await CaptionAsync(socket, 1, first, "", false);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            await model.SendTextAsync(FlowDraft(2, "The next"));
            await CaptionAsync(socket, 2, "The next", "", false);
            await model.SendTextAsync(FlowDraft(2, second));
            await CaptionAsync(socket, 2, second, "", false);
            Assert.Single(factory.Upstream.Calls);
        }
        finally { release.TrySetResult(); }
        if (preview) await CaptionAsync(socket, 1, first, "translated", false);
        await CaptionAsync(socket, 1, first, "translated", true);
        await model.SendTextAsync(RecoveryFrame(2, second));
        await CaptionAsync(socket, 2, second, "", false);
        await CaptionAsync(socket, 2, second, "translated", true);
        await FinishPreviewSessionAsync(socket, model);
        Assert.Equal([first, second], factory.Upstream.Calls.Select(c => ReadPhrase(c.Body)));
    }

    [Fact]
    public async Task Standard_flow_translates_next_stable_opening_before_old_tail_without_another_frameAsync()
    {
        var factory = await FreshFactoryAsync();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Standard);
        using var model = factory.StandardSocket;
        using var socket = await OpenStandardAsync(factory, http, model);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var early = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        factory.Upstream.BeforeReplyAsync = (_, ct) =>
        {
            if (factory.Upstream.Calls.Count == 1) return release.Task.WaitAsync(ct);
            early.TrySetResult();
            return Task.CompletedTask;
        };
        const string old = "We are leaving.", start = "Here comes the train.", draft = start + " Please wait";
        try
        {
            await model.SendTextAsync(RecoveryFrame(1, old));
            await CaptionAsync(socket, 1, old, "", false);
            await model.SendTextAsync(FlowDraft(2, start));
            await CaptionAsync(socket, 2, start, "", false);
            await model.SendTextAsync(FlowDraft(2, draft));
            await CaptionAsync(socket, 2, draft, "", false);
            await early.Task.WaitAsync(TimeSpan.FromSeconds(1));
            await model.SendTextAsync(RecoveryFrame(2, draft));
            await CaptionAsync(socket, 2, draft, "", false);
        }
        finally { release.TrySetResult(); }
        await CaptionAsync(socket, 1, old, "translated", true);
        await CaptionAsync(socket, 2, draft, "translated", false);
        await CaptionAsync(socket, 2, draft, "translatedtranslated", true);
        await FinishPreviewSessionAsync(socket, model);
        Assert.Equal([old, start, "Please wait"], factory.Upstream.Calls.Select(c => ReadPhrase(c.Body)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Standard_flow_stop_flushes_queued_finals_in_order_with_bounded_graceAsync(bool overloaded)
    {
        var factory = await FreshFactoryAsync();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Standard);
        using var model = factory.StandardSocket;
        using var socket = await OpenStandardAsync(factory, http, model);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        factory.Upstream.BeforeReplyAsync = async (_, ct) =>
        {
            await release.Task.WaitAsync(ct);
            await Task.Delay(1200, ct);
        };
        string[] phrases = overloaded ? ["Yes.", "No.", "Maybe.", "Okay.", "Ready."] : ["Yes.", "No.", "Maybe."];
        try
        {
            for (int i = 0; i < phrases.Length; i++)
            {
                await model.SendTextAsync(RecoveryFrame(i + 1, phrases[i]));
                await CaptionAsync(socket, i + 1, phrases[i], "", false);
            }
            await model.SendTextAsync(RecoveryFrame(1, phrases[0]));
            await socket.SendTextAsync("""{"type":"stop"}""");
            await ReadStandardActionAsync(model, "finish-task");
            await model.SendTextAsync("""{"header":{"event":"task-finished"}}""");
        }
        finally { release.TrySetResult(); }
        for (int i = 0; i < phrases.Length; i++)
            await CaptionAsync(socket, i + 1, phrases[i], i < 4 ? "translated" : "", true);
        if (!overloaded) await ReceiveAsync(socket, "finished");
        else
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            var close = await socket.ReceiveAsync(new ArraySegment<byte>(new byte[256]), deadline.Token);
            Assert.Equal(WebSocketMessageType.Close, close.MessageType);
        }
        Assert.Equal(phrases, factory.Upstream.Calls.Select(c => ReadPhrase(c.Body)));
    }

    [Fact]
    public async Task Standard_flow_confirms_finished_after_idle_tail_budget_if_nothing_was_cut_shortAsync()
    {
        var factory = await FreshFactoryAsync();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Standard);
        using var model = factory.StandardSocket;
        using var socket = await OpenStandardAsync(factory, http, model);
        await model.SendTextAsync(RecoveryFrame(1, "Ready."));
        await CaptionAsync(socket, 1, "Ready.", "", false);
        await CaptionAsync(socket, 1, "Ready.", "translated", true);
        await socket.SendTextAsync("""{"type":"stop"}""");
        await ReadStandardActionAsync(model, "finish-task");
        await Task.Delay(3350);
        await model.SendTextAsync("""{"header":{"event":"task-finished"}}""");
        await ReceiveAsync(socket, "finished");
    }

    [Fact]
    public async Task Standard_flow_reserves_space_for_a_preview_tail_when_more_finals_arriveAsync()
    {
        var factory = await FreshFactoryAsync();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Standard);
        using var model = factory.StandardSocket;
        using var socket = await OpenStandardAsync(factory, http, model);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var later = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        factory.Upstream.BeforeReplyAsync = (_, ct) =>
        {
            if (factory.Upstream.Calls.Count == 1) return release.Task.WaitAsync(ct);
            if (factory.Upstream.Calls.Count > 2) return later.Task.WaitAsync(ct);
            ready.TrySetResult();
            return Task.CompletedTask;
        };
        const string first = "Stop.", start = "Here comes the train.", second = start + " Please wait.";
        await model.SendTextAsync(RecoveryFrame(1, first));
        await CaptionAsync(socket, 1, first, "", false);
        await model.SendTextAsync(FlowDraft(2, start));
        await CaptionAsync(socket, 2, start, "", false);
        await model.SendTextAsync(FlowDraft(2, second));
        await CaptionAsync(socket, 2, second, "", false);
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(1));
        string[] rest = [second, "Wait.", "Ready."];
        for (int i = 0; i < rest.Length; i++)
        {
            await model.SendTextAsync(RecoveryFrame(i + 2, rest[i]));
            await CaptionAsync(socket, i + 2, rest[i], "", false);
        }
        release.TrySetResult();
        await CaptionAsync(socket, 1, first, "translated", true);
        await CaptionAsync(socket, 2, second, "translated", false);
        await model.SendTextAsync(FlowDraft(5, "More"));
        await CaptionAsync(socket, 5, "More", "", false);
        try { Assert.Equal(4, factory.Upstream.Calls.Count); }
        finally { later.TrySetResult(); }
        for (int i = 0; i < rest.Length; i++)
            await CaptionAsync(socket, i + 2, rest[i], i == 0 ? "translatedtranslated" : "translated", true);
        await FinishPreviewSessionAsync(socket, model);
    }

    [Fact]
    public async Task Standard_flow_completed_tail_releases_capacity_while_older_preview_is_pendingAsync()
    {
        var factory = await FreshFactoryAsync();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Standard);
        using var model = factory.StandardSocket;
        using var socket = await OpenStandardAsync(factory, http, model);
        var preview = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var third = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        factory.Upstream.BeforeReplyAsync = (_, ct) =>
        {
            if (factory.Upstream.Calls.Count == 3) third.TrySetResult();
            if (factory.Upstream.Calls.Count != 1) return Task.CompletedTask;
            preview.TrySetResult();
            return release.Task.WaitAsync(ct);
        };
        const string first = "We made it to the station.", full = first + " Wait for me.";
        try
        {
            await DraftAsync(socket, model, first);
            await DraftAsync(socket, model, first + " Wait");
            await preview.Task.WaitAsync(TimeSpan.FromSeconds(5));
            string[] phrases = [full, "No.", "Maybe."];
            for (int i = 0; i < phrases.Length; i++)
            {
                await model.SendTextAsync(RecoveryFrame(i + 1, phrases[i]));
                await CaptionAsync(socket, i + 1, phrases[i], "", false);
            }
            await third.Task.WaitAsync(TimeSpan.FromSeconds(1));
        }
        finally { release.TrySetResult(); }
        await CaptionAsync(socket, 1, full, "translated", false);
        await CaptionAsync(socket, 1, full, "translatedtranslated", true);
        await CaptionAsync(socket, 2, "No.", "translated", true);
        await CaptionAsync(socket, 3, "Maybe.", "translated", true);
        await FinishPreviewSessionAsync(socket, model);
        Assert.Equal([first, "No.", "Maybe.", "Wait for me."], factory.Upstream.Calls.Select(c => ReadPhrase(c.Body)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Standard_flow_burst_of_short_answers_keeps_the_next_draft_liveAsync(bool blockAll)
    {
        var factory = await FreshFactoryAsync();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Standard);
        using var model = factory.StandardSocket;
        using var socket = await OpenStandardAsync(factory, http, model);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        factory.Upstream.BeforeReplyAsync = (_, ct) => blockAll || factory.Upstream.Calls.Count == 1
            ? release.Task.WaitAsync(ct) : Task.CompletedTask;
        string[] phrases = ["Yes.", "Go!", "Wait.", "Now.", "Okay."];
        try
        {
            for (int i = 0; i < phrases.Length; i++)
            {
                await model.SendTextAsync(RecoveryFrame(i + 1, phrases[i]));
                await CaptionAsync(socket, i + 1, phrases[i], "", false);
            }
            await model.SendTextAsync(FlowDraft(6, "Are you ready"));
            await CaptionAsync(socket, 6, "Are you ready", "", false).WaitAsync(TimeSpan.FromSeconds(1));
            if (blockAll) Assert.InRange(factory.Upstream.Calls.Count, 1, 2);
        }
        finally { release.TrySetResult(); }
        for (int i = 0; i < phrases.Length; i++)
            await CaptionAsync(socket, i + 1, phrases[i], "translated", true);
        await FinishPreviewSessionAsync(socket, model);
        Assert.Equal(phrases, factory.Upstream.Calls.Select(c => ReadPhrase(c.Body)));
    }

    [Theory]
    [InlineData("abort")]
    [InlineData("fragment")]
    [InlineData("invalid")]
    [InlineData("error")]
    public async Task Standard_flow_preserves_confirmed_source_on_upstream_failureAsync(string reason)
    {
        var factory = await FreshFactoryAsync();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Standard);
        using var model = factory.StandardSocket;
        using var socket = await OpenStandardAsync(factory, http, model);
        factory.Upstream.BeforeReplyAsync = (_, ct) => Task.Delay(160, ct);
        const string first = "This part was confirmed.";
        await model.SendTextAsync(RecoveryFrame(1, first));
        await CaptionAsync(socket, 1, first, "", false);
        if (reason == "abort") model.Abort();
        else if (reason == "invalid") await model.SendTextAsync("{");
        else if (reason == "fragment")
        {
            await model.SendAsync(new ArraySegment<byte>("{"u8.ToArray()), WebSocketMessageType.Text, false, default);
            await model.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", default);
        }
        else await model.SendTextAsync("""{"header":{"event":"task-failed"}}""");
        await CaptionAsync(socket, 1, first, "translated", true);
        if (reason != "error") return;
        var error = await ReceiveAsync(socket, "error");
        Assert.Equal("recognition_failed", error.GetProperty("code").GetString());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Standard_flow_stop_settles_first_recovery_while_next_tail_is_pendingAsync(bool recover)
    {
        var factory = await FreshFactoryAsync();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Standard);
        using var model = factory.StandardSocket;
        using var socket = await OpenStandardAsync(factory, http, model);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var next = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        factory.Upstream.BeforeReplyAsync = async (_, ct) =>
        {
            if (factory.Upstream.Calls.Count == 2)
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(ct);
            }
            else if (factory.Upstream.Calls.Count == 3) await next.Task.WaitAsync(ct);
        };
        int responses = 0;
        factory.Upstream.Responder = (_, _) => Interlocked.Increment(ref responses) is 1 or 3
            ? StubUpstreamHandler.Json("{}", HttpStatusCode.BadGateway) : PhraseResponse("ok");
        await model.SendTextAsync(RecoveryFrame(1, "Wait."));
        await CaptionAsync(socket, 1, "Wait.", "", false);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(4));
        await model.SendTextAsync(RecoveryFrame(2, "Now."));
        await CaptionAsync(socket, 2, "Now.", "", false);
        await socket.SendTextAsync("""{"type":"stop"}""");
        await ReadStandardActionAsync(model, "finish-task");
        await model.SendTextAsync("""{"header":{"event":"task-finished"}}""");
        if (recover) release.TrySetResult();
        try { await CaptionAsync(socket, 1, "Wait.", recover ? "ok" : "", true).WaitAsync(TimeSpan.FromSeconds(1)); }
        finally { next.TrySetResult(); }
        await CaptionAsync(socket, 2, "Now.", "ok", true);
        await ReceiveAsync(socket, "finished");
        Assert.Equal(recover ? 4 : 3, factory.Upstream.Calls.Count);
    }

    private static string FlowDraft(int id, string text) => JsonSerializer.Serialize(new
    {
        header = new { @event = "result-generated" },
        payload = new { output = new { sentence = new { sentence_id = id, text } } }
    });
}
