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

    [Fact]
    public async Task A_cancelled_miss_keeps_the_active_selection_and_reports_the_resolved_direction()
    {
        using var provider = new WaitingProvider(immediate: "Cached selection");
        var service = new TranslationService(provider);
        await service.TranslateAsync("Cached selection", Settings());
        var pending = service.TranslateAsync("Still translating", Settings());
        var token = new CancellationToken(canceled: true);

        var rejected = await service.TranslateAsync("  Uncached  ", Settings(), token);
        Assert.Equal(TranslationErrorCode.Cancelled, rejected.Error?.Code);
        Assert.Equal(("  Uncached  ", "en", "zh"), (rejected.RequestText, rejected.SourceLanguage, rejected.TargetLanguage));
        Assert.False(provider.Requests[1].Token.IsCancellationRequested);

        // 已有结果不必再访问上游。截图取缓存不替代划词，新的交互输入才替代它。
        Assert.True((await service.TranslateScreenshotAsync("Cached selection", Settings(), token)).FromCache);
        Assert.False(provider.Requests[1].Token.IsCancellationRequested);
        Assert.True((await service.TranslateAsync("Cached selection", Settings(), token)).FromCache);
        Assert.True(provider.Requests[1].Token.IsCancellationRequested);
        provider.Resume();
        Assert.Equal(TranslationErrorCode.Cancelled, (await pending).Error?.Code);
        Assert.Equal(2, provider.Requests.Count);
    }

    [Theory]
    [InlineData(TranslationWorkload.Text)]
    [InlineData(TranslationWorkload.Screenshot)]
    public async Task Provider_failure_is_not_cached_and_a_retry_can_fill_the_shared_cache(TranslationWorkload workload)
    {
        using var provider = new FakeProvider();
        var service = new TranslationService(provider);
        var success = provider.Handler;
        provider.Handler = request =>
        {
            Assert.Equal(workload, request.Workload);
            throw new IOException("Synthetic provider failure.");
        };
        Task<TranslationResult> SendAsync() => workload == TranslationWorkload.Text
            ? service.TranslateAsync("Retry input", Settings())
            : service.TranslateScreenshotAsync("Retry input", Settings());

        await Assert.ThrowsAsync<IOException>(SendAsync);
        provider.Handler = success;
        var retry = await SendAsync();

        Assert.True(retry.Succeeded);
        Assert.False(retry.FromCache);
        Assert.True((await service.TranslateAsync("Retry input", Settings())).FromCache);
        Assert.True((await service.TranslateScreenshotAsync("Retry input", Settings())).FromCache);
        Assert.Equal(2, provider.Calls);
    }

    [Fact]
    public async Task An_unreleased_translation_times_out_and_can_be_retried_without_a_cache_hit()
    {
        using var provider = new WaitingProvider { WaitTimeout = TimeSpan.Zero };
        var service = new TranslationService(provider);
        // 外层只负责取消，避免把保护测试的超时误当成替身自身的超时。
        using var watchdog = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        const string text = "Unreleased request";
        await Assert.ThrowsAsync<TimeoutException>(() => service.TranslateAsync(text, Settings()).WaitAsync(watchdog.Token));

        provider.Resume();
        var retry = await service.TranslateAsync(text, Settings());
        Assert.True(retry.Succeeded);
        Assert.False(retry.FromCache);
        Assert.Equal(2, provider.Requests.Count);
    }

    private sealed class WaitingProvider(string? immediate = null) : ITranslationProvider
    {
        private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TimeSpan WaitTimeout { get; init; } = TimeSpan.FromSeconds(5);
        public List<(TranslationWorkload Workload, CancellationToken Token)> Requests { get; } = [];
        public async Task<TranslationResult> TranslateAsync(TranslationRequest request, CancellationToken cancellationToken)
        {
            Requests.Add((request.Workload, cancellationToken));
            // 故意等到释放才返回，模拟上游忽略取消的迟到响应；漏掉 Resume 时也要让测试有界失败。
            if (request.Text != immediate) await _ready.Task.WaitAsync(WaitTimeout);
            return new TranslationResult(request.Text, "译文", "en", "zh", request.Model, 1, false);
        }

        public void Resume() => _ready.TrySetResult();
        public void Dispose() => Resume();
    }

    [Fact]
    public async Task NewRequest_Cancels_PreviousInFlight()
    {
        using var provider = new WaitingProvider(immediate: "fast");
        var service = new TranslationService(provider);
        var slow = service.TranslateAsync("slow", Settings());

        Assert.True((await service.TranslateAsync("fast", Settings())).Succeeded);

        provider.Resume();
        Assert.Equal(TranslationErrorCode.Cancelled, (await slow).Error?.Code);
        Assert.False((await service.TranslateAsync("slow", Settings())).FromCache);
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

        public Task<CapturedSelection>? PendingRead { get; set; }
        public TriggerEvent? ReadTrigger { get; private set; }
        public CapturedSelection? FallbackSource { get; private set; }

        public Task<CapturedSelection> ReadSelectionAsync(TriggerEvent trigger, CancellationToken ct)
        {
            ReadTrigger = trigger;
            return PendingRead ?? Task.FromResult(OnRead(trigger.Point) with
            {
                Anchor = trigger.Point, SourceWindowHandle = trigger.SourceWindowHandle, SourceProcessName = trigger.SourceProcessName,
            });
        }

        public Task<CapturedSelection> ReadViaClipboardAsync(CapturedSelection source, CancellationToken ct)
        {
            FallbackSource = source;
            var hwnd = source.SourceWindowHandle;
            var anchor = source.Anchor;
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
    public async Task ParagraphSelection_KeepsBreaksInOneRequestAndDoesNotShareFlattenedCache()
    {
        var presenter = new FakePresenter();
        var provider = new FakeProvider();
        var service = new TranslationService(provider);
        using var coordinator = new SelectionCoordinator(new FakeCapture(), presenter, service, AppSettings.Default);
        var source = new CapturedSelection("first   line  \r\n\r\n  \r\n next line", [], default, CaptureMethod.UiAutomation,
            "editor", 17, [2], true);
        await coordinator.TranslateCapturedAsync(source);
        await coordinator.TranslateCapturedAsync(source with { Text = "first line next line" });
        await coordinator.TranslateCapturedAsync(source);
        Assert.Equal(["loading", "card:译:first line\n\nnext line", "loading", "card:译:first line next line",
            "loading", "card:译:first line\n\nnext line"], presenter.Shown);
        Assert.Equal(2, provider.Calls);
    }

    [Theory]
    [InlineData("\u2028")]
    [InlineData("\u2029")]
    [InlineData("\u0085")]
    [InlineData("\f")]
    public async Task UnicodeSelectionBreaks_ShareLineFeedCacheButNotSingleLineCache(string separator)
    {
        var presenter = new FakePresenter();
        var provider = new FakeProvider();
        var service = new TranslationService(provider);
        using var coordinator = new SelectionCoordinator(new FakeCapture(), presenter, service, AppSettings.Default);
        var source = new CapturedSelection("first second", [], default, CaptureMethod.UiAutomation,
            "editor", 17, [2], true);
        await coordinator.TranslateCapturedAsync(source);
        await coordinator.TranslateCapturedAsync(source with { Text = $"first{separator}second" });
        await coordinator.TranslateCapturedAsync(source with { Text = "first\nsecond" });
        Assert.Equal(["loading", "card:译:first second", "loading", "card:译:first\nsecond",
            "loading", "card:译:first\nsecond"], presenter.Shown);
        Assert.Equal(2, provider.Calls);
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
    public async Task HotkeyPreservesSourceAndEditorIdentityOnClipboardRetry()
    {
        var capture = new FakeCapture
        {
            OnRead = p => CapturedSelection.Failed(p, "editor", 55) with
            {
                SourceElementRuntimeId = [1, 2], IsUnverifiedEditor = true,
            },
        };
        using var coordinator = new SelectionCoordinator(capture, new FakePresenter(),
            new TranslationService(new FakeProvider()), AppSettings.Default);
        var trigger = new TriggerEvent(TriggerKind.Hotkey, new ScreenPoint(10, 50), 55, "editor", 12);
        await coordinator.HandleTriggerAsync(trigger);
        Assert.Equal(trigger, capture.ReadTrigger);
        Assert.Equal(55, capture.FallbackSource!.SourceWindowHandle);
        Assert.Equal(new[] { 1, 2 }, capture.FallbackSource.SourceElementRuntimeId);
        Assert.True(capture.FallbackSource.IsUnverifiedEditor);
    }

    [Fact]
    public async Task LateHotkeyCannotCopyOrHideANewerTranslation()
    {
        var pending = new TaskCompletionSource<CapturedSelection>(TaskCreationOptions.RunContinuationsAsynchronously);
        var capture = new FakeCapture { PendingRead = pending.Task };
        var presenter = new FakePresenter();
        using var coordinator = new SelectionCoordinator(capture, presenter, new TranslationService(new FakeProvider()), AppSettings.Default);
        var slow = coordinator.HandleTriggerAsync(new TriggerEvent(TriggerKind.Hotkey, default, 16, "editor", 1));
        await coordinator.TranslateCapturedAsync(new CapturedSelection("Earth", [], default, CaptureMethod.UiAutomation,
            "editor", 16, [2], true));
        pending.SetResult(CapturedSelection.Failed(default, "editor", 16));
        await slow;
        Assert.Equal(0, capture.FallbackCalls);
        Assert.Equal(new[] { "loading", "card:译:Earth" }, presenter.Shown);
    }

    [Fact]
    public async Task LateToolbarRereadCannotOverwriteNewerHotkey()
    {
        var capture = new FakeCapture { OnRead = point => CapturedSelection.Empty(point) with { Text = "Mars" } };
        var presenter = new FakePresenter();
        using var coordinator = new SelectionCoordinator(capture, presenter, new TranslationService(new FakeProvider()), AppSettings.Default);
        var pending = new TaskCompletionSource<CapturedSelection?>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken old = default;
        var first = coordinator.HandleToolbarAsync(ct => { old = ct; return pending.Task; });
        await coordinator.HandleTriggerAsync(new TriggerEvent(TriggerKind.Hotkey, default, 16, "editor", 10));
        pending.SetResult(CapturedSelection.Empty(default) with { Text = "Earth" });
        await first;
        Assert.True(old.IsCancellationRequested);
        Assert.Equal(new[] { "loading", "card:译:Mars" }, presenter.Shown);
    }

    [Fact]
    public async Task ReplacementKeepsUpdateBlockedUntilTheCurrentReadFinishes()
    {
        using var coordinator = new SelectionCoordinator(new FakeCapture(), new FakePresenter(),
            new TranslationService(new FakeProvider()), AppSettings.Default);
        var first = new TaskCompletionSource<CapturedSelection?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource<CapturedSelection?>(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.False(coordinator.IsBusy);
        var previous = coordinator.HandleToolbarAsync(_ => first.Task);
        var current = coordinator.HandleToolbarAsync(_ => second.Task);
        first.SetResult(null);
        await previous;
        Assert.True(coordinator.IsBusy);
        second.SetResult(null);
        await current;
        Assert.False(coordinator.IsBusy);
    }

    [Fact]
    public async Task ClosingDuringToolbarReadDismissesResultAndCancelsPendingCopy()
    {
        var presenter = new FakePresenter();
        using var coordinator = new SelectionCoordinator(new FakeCapture(), presenter,
            new TranslationService(new FakeProvider()), AppSettings.Default);
        var pending = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var copied = false;
        var first = coordinator.HandleToolbarAsync(async ct =>
        {
            await pending.Task;
            ct.ThrowIfCancellationRequested();
            copied = true;
            return null;
        });
        coordinator.CancelPending();
        pending.SetResult(true);
        await first;
        Assert.False(copied);
        Assert.Empty(presenter.Shown);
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
