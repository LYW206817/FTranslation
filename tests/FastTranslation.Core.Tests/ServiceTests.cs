using FastTranslation.Core;
using Xunit;

namespace FastTranslation.Core.Tests;

public sealed class FakeProvider : ITranslationProvider
{
    public volatile int Calls;
    public Func<TranslationRequest, TranslationResult> Handler = r =>
        new TranslationResult(r.Text, "译:" + r.Text, r.SourceLanguage, r.TargetLanguage, r.Model, 10, false);

    public Task<TranslationResult> TranslateAsync(TranslationRequest request, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref Calls);
        return Task.FromResult(Handler(request));
    }

    public void Dispose() { }
}

public class TranslationServiceTests
{
    private static AppSettings Settings() => new() { Model = "m", TargetLanguage = "auto" };

    [Fact]
    public async Task EmptyInput_ShortCircuits_WithoutProviderCall()
    {
        var provider = new FakeProvider();
        var service = new TranslationService(provider);
        var result = await service.TranslateAsync("   ", Settings());
        Assert.False(result.Succeeded);
        Assert.Equal(0, provider.Calls);
    }

    [Fact]
    public async Task TooLongInput_FailsFast()
    {
        var provider = new FakeProvider();
        var service = new TranslationService(provider);
        var result = await service.TranslateAsync(new string('a', TranslationRequest.MaxInputLength + 1), Settings());
        Assert.Equal(TranslationErrorCode.ContentTooLong, result.Error?.Code);
        Assert.Equal(0, provider.Calls);
    }

    [Fact]
    public async Task Signed_out_translation_returns_sign_in_error_without_calling_the_provider()
    {
        var provider = new FakeProvider();
        var service = new TranslationService(provider, canTranslate: () => false);

        var result = await service.TranslateAsync("hello", Settings());

        Assert.Equal(TranslationErrorCode.NotSignedIn, result.Error?.Code);
        Assert.Equal(0, provider.Calls);
    }

    [Fact]
    public async Task Signing_out_after_a_cached_translation_blocks_and_does_not_serve_the_cache()
    {
        var signedIn = true;
        var provider = new FakeProvider();
        var service = new TranslationService(provider, canTranslate: () => signedIn);
        Assert.True((await service.TranslateAsync("hello", Settings())).Succeeded);

        signedIn = false;
        var result = await service.TranslateAsync("hello", Settings());

        Assert.Equal(TranslationErrorCode.NotSignedIn, result.Error?.Code);
        Assert.False(result.FromCache);
    }

    [Fact]
    public async Task SecondIdenticalRequest_HitsCache()
    {
        var provider = new FakeProvider();
        var service = new TranslationService(provider);
        await service.TranslateAsync("hello", Settings());
        var second = await service.TranslateAsync("hello", Settings());
        Assert.True(second.FromCache);
        Assert.Equal(1, provider.Calls);
    }

    [Fact]
    public async Task Caller_cancellation_discards_a_late_response_without_caching_it()
    {
        using var caller = new CancellationTokenSource();
        using var provider = new FakeProvider
        {
            Handler = request =>
            {
                caller.Cancel();
                return new TranslationResult(request.Text, "late", "auto", "Chinese", "fixture", 1, false);
            },
        };
        var service = new TranslationService(provider);

        var cancelled = await service.TranslateAsync("sample", Settings(), caller.Token);
        var retry = await service.TranslateAsync("sample", Settings());

        Assert.Equal(TranslationErrorCode.Cancelled, cancelled.Error?.Code);
        Assert.True(retry.Succeeded);
        Assert.False(retry.FromCache);
        Assert.Equal(2, provider.Calls);
    }

    [Fact]
    public async Task Selection_and_ocr_text_share_cache_but_do_not_replace_each_others_work()
    {
        using var provider = new WaitingProvider();
        var service = new TranslationService(provider);
        var selection = service.TranslateAsync("First selection", Settings());
        var screenshot = service.TranslateScreenshotAsync("Screen text", Settings());
        Assert.False(provider.Requests[0].Token.IsCancellationRequested);
        var newer = service.TranslateAsync("Next selection", Settings());

        Assert.True(provider.Requests[0].Token.IsCancellationRequested);
        Assert.False(provider.Requests[1].Token.IsCancellationRequested);
        Assert.Equal([TranslationWorkload.Text, TranslationWorkload.Screenshot, TranslationWorkload.Text],
            provider.Requests.Select(r => r.Workload));
        provider.Resume();
        Assert.Equal(TranslationErrorCode.Cancelled, (await selection).Error?.Code);
        Assert.True((await screenshot).Succeeded);
        Assert.True((await newer).Succeeded);
        Assert.True((await service.TranslateAsync("Screen text", Settings())).FromCache);
        Assert.Equal(3, provider.Requests.Count);
    }

    [Fact]
    public async Task A_cached_selection_supersedes_the_previous_selection_but_not_an_active_screenshot()
    {
        using var provider = new WaitingProvider(immediate: "Cached words");
        var service = new TranslationService(provider);
        var old = service.TranslateAsync("Previous selection", Settings());
        var screen = service.TranslateScreenshotAsync("Current screenshot", Settings());
        Assert.True((await service.TranslateScreenshotAsync("Cached words", Settings())).Succeeded);

        Assert.True((await service.TranslateAsync("Cached words", Settings())).FromCache);
        Assert.True(provider.Requests[0].Token.IsCancellationRequested);
        Assert.False(provider.Requests[1].Token.IsCancellationRequested);
        provider.Resume();
        Assert.Equal(TranslationErrorCode.Cancelled, (await old).Error?.Code);
        Assert.True((await screen).Succeeded);
    }

    [Fact]
    public async Task Concurrent_selection_and_screenshot_of_identical_text_use_only_one_cache_entry()
    {
        using var provider = new WaitingProvider();
        var service = new TranslationService(provider);
        var selection = service.TranslateAsync("Shared text", Settings());
        var screen = service.TranslateScreenshotAsync("Shared text", Settings());
        provider.Resume();
        await Task.WhenAll(selection, screen);

        // 两条并行管线写同一个键不能提前挤掉第一个缓存项，否则会再次调用上游。
        for (var i = 1; i < 500; i++)
            await service.TranslateAsync($"Different text {i}", Settings());
        Assert.True((await service.TranslateScreenshotAsync("Shared text", Settings())).FromCache);
    }

    private sealed class WaitingProvider(string? immediate = null) : ITranslationProvider
    {
        private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<(TranslationWorkload Workload, CancellationToken Token)> Requests { get; } = [];
        public async Task<TranslationResult> TranslateAsync(TranslationRequest request, CancellationToken cancellationToken)
        {
            Requests.Add((request.Workload, cancellationToken));
            if (request.Text != immediate) await _ready.Task;
            return new TranslationResult(request.Text, "译文", "en", "zh", request.Model, 1, false);
        }

        public void Resume() => _ready.TrySetResult();
        public void Dispose() => Resume();
    }

    [Fact]
    public async Task NewRequest_Cancels_PreviousInFlight()
    {
        var entered = new TaskCompletionSource();
        var gate = new TaskCompletionSource();
        var provider = new FakeProvider
        {
            Handler = r =>
            {
                if (r.Text == "slow") { entered.TrySetResult(); gate.Task.Wait(5000); }
                return new TranslationResult(r.Text, "x", r.SourceLanguage, r.TargetLanguage, r.Model, 1, false);
            },
        };
        var service = new TranslationService(provider);

        var slowTask = Task.Run(() => service.TranslateAsync("slow", Settings()));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2)); // 此时慢请求正停在被伪造的 provider 内部
        var fast = await service.TranslateAsync("fast", Settings());
        Assert.True(fast.Succeeded);

        gate.TrySetResult();
        var slowResult = await slowTask;
        Assert.Equal(TranslationErrorCode.Cancelled, slowResult.Error?.Code);
    }
}

public class SelectionCoordinatorTests
{
    private sealed class FakeCapture : ISelectionCapture
    {
        public event Action<TriggerEvent>? TriggerRaised;
        public Func<ScreenPoint, CapturedSelection> OnRead = _ => CapturedSelection.Empty(default);
        public int FallbackCalls;
        public bool FallbackReturnsText = true;

        public Task<CapturedSelection> ReadSelectionAsync(ScreenPoint point, CancellationToken ct) => Task.FromResult(OnRead(point));

        public Task<CapturedSelection> ReadViaClipboardAsync(long hwnd, ScreenPoint anchor, CancellationToken ct)
        {
            FallbackCalls++;
            return Task.FromResult(FallbackReturnsText
                ? new CapturedSelection("clip text", Array.Empty<ScreenRect>(),
                    default, CaptureMethod.ClipboardFallback, "notepad", hwnd, null, false)
                : CapturedSelection.Failed(anchor, "notepad", hwnd));
        }

        public void Raise(TriggerEvent e) => TriggerRaised?.Invoke(e);
    }

    private sealed class FakePresenter : IResultPresenter
    {
        public List<string> Shown = new();
        public void ShowLoading(string previewText, CapturedSelection source) => Shown.Add("loading");
        public void ShowCard(TranslationResult result, CapturedSelection source) => Shown.Add("card:" + result.TranslatedText);
        public void ShowTransientError(string message) => Shown.Add("err:" + message);
        public void HideCard() => Shown.Add("hide");
    }

    [Fact]
    public async Task EmptyCapture_Notifies_WhenFallbackDisabled()
    {
        var capture = new FakeCapture();
        var presenter = new FakePresenter();
        var service = new TranslationService(new FakeProvider());
        var settings = AppSettings.Default();
        settings.ClipboardFallbackEnabled = false;
        CaptureEmptyReason? reason = null;
        using var coordinator = new SelectionCoordinator(
            capture, presenter, service, () => settings, captureEmptyHint: r => reason = r);

        await coordinator.HandleTriggerAsync(new TriggerEvent(TriggerKind.DragSelect, new ScreenPoint(1, 1), 5, "notepad", 0));

        Assert.Equal(CaptureEmptyReason.ClipboardDisabled, reason);
        Assert.DoesNotContain(presenter.Shown, s => s.StartsWith("card"));
        Assert.Equal(0, capture.FallbackCalls);
    }

    [Fact]
    public async Task EmptyCapture_Notifies_WhenClipboardHasNoText()
    {
        var capture = new FakeCapture { FallbackReturnsText = false };
        var presenter = new FakePresenter();
        var service = new TranslationService(new FakeProvider());
        CaptureEmptyReason? reason = null;
        using var coordinator = new SelectionCoordinator(
            capture, presenter, service, () => AppSettings.Default(), captureEmptyHint: r => reason = r);

        await coordinator.HandleTriggerAsync(new TriggerEvent(TriggerKind.DragSelect, new ScreenPoint(1, 1), 5, "notepad", 0));

        Assert.Equal(CaptureEmptyReason.ClipboardNoText, reason);
        Assert.Equal(1, capture.FallbackCalls);
        Assert.DoesNotContain(presenter.Shown, s => s.StartsWith("card"));
    }

    [Fact]
    public async Task EmptyCapture_UsesClipboardFallback_WhenEnabled()
    {
        var capture = new FakeCapture();
        var presenter = new FakePresenter();
        var service = new TranslationService(new FakeProvider());
        using var coordinator = new SelectionCoordinator(capture, presenter, service, () => AppSettings.Default());

        await coordinator.HandleTriggerAsync(new TriggerEvent(TriggerKind.DragSelect, new ScreenPoint(1, 1), 5, "notepad", 0));

        Assert.Equal(1, capture.FallbackCalls);
        Assert.Contains(presenter.Shown, s => s.StartsWith("card:译:clip text"));
    }

    [Fact]
    public async Task TerminalHost_NeverUsesClipboardFallback()
    {
        var capture = new FakeCapture();
        var presenter = new FakePresenter();
        var service = new TranslationService(new FakeProvider());
        CaptureEmptyReason? reason = null;
        using var coordinator = new SelectionCoordinator(
            capture, presenter, service, () => AppSettings.Default(), captureEmptyHint: r => reason = r);

        await coordinator.HandleTriggerAsync(new TriggerEvent(TriggerKind.DragSelect, new ScreenPoint(1, 1), 5, "WindowsTerminal", 0));

        Assert.Equal(0, capture.FallbackCalls);
        Assert.Equal(CaptureEmptyReason.ClipboardRisky, reason);
    }

    [Fact]
    public async Task ExcludedProcess_Ignored()
    {
        var capture = new FakeCapture();
        var presenter = new FakePresenter();
        var service = new TranslationService(new FakeProvider());
        var settings = AppSettings.Default();
        settings.ExcludedProcesses.Add("PrivateApp");
        var hints = 0;
        using var coordinator = new SelectionCoordinator(
            capture, presenter, service, () => settings, captureEmptyHint: _ => hints++);

        await coordinator.HandleTriggerAsync(new TriggerEvent(TriggerKind.DragSelect, new ScreenPoint(1, 1), 5, "PrivateApp", 0));

        Assert.Equal(0, hints);
        Assert.DoesNotContain(presenter.Shown, s => s.StartsWith("card"));
    }
}
