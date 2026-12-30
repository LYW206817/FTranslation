using Xunit;

namespace FastTranslation.Core.Tests;

public sealed class SelectionCompletionTests
{
    private static readonly CapturedSelection Word = new("Earth", [], default,
        CaptureMethod.UiAutomation, "test", 32, [10], false);

    [Fact]
    public async Task TransportCancellationDoesNotLeaveTheCardLoading()
    {
        var ui = new TestUi();
        using var provider = new FakeProvider { Handler = _ => throw new TaskCanceledException() };
        using var coordinator = new SelectionCoordinator(ui, ui, new TranslationService(provider), AppSettings.Default);
        await coordinator.TranslateCapturedAsync(Word);

        Assert.Equal(1, ui.LoadingCount);
        Assert.Equal(Word.Text, ui.Result?.RequestText);
        Assert.NotNull(ui.Result?.Error);
        Assert.Equal(1, provider.Calls);
        Assert.False(coordinator.IsBusy);
    }

    [Fact]
    public async Task AbortedReadIsVisibleUnlessSuperseded()
    {
        var ui = new TestUi();
        using var coordinator = new SelectionCoordinator(ui, ui, new TranslationService(new FakeProvider()), AppSettings.Default);
        await coordinator.HandleToolbarAsync(_ => throw new OperationCanceledException());
        Assert.Single(ui.Errors);
        Assert.Equal(0, ui.LoadingCount);

        var pending = new TaskCompletionSource<CapturedSelection?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = coordinator.HandleToolbarAsync(_ => pending.Task);
        await coordinator.TranslateCapturedAsync(Word);
        pending.SetCanceled();
        await first;
        Assert.Single(ui.Errors);
        Assert.Equal(Word.Text, ui.Result?.RequestText);
    }

    [Fact]
    public async Task StalledResponseTimesOutAndCannotOverwriteNewWord()
    {
        var ui = new TestUi();
        using var provider = new StalledProvider();
        using var coordinator = new SelectionCoordinator(ui, ui, new TranslationService(provider), AppSettings.Default)
        {
            TranslationTimeout = TimeSpan.FromMilliseconds(70),
        };
        await coordinator.TranslateCapturedAsync(Word).WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(TranslationErrorCode.GatewayResultUnavailable, ui.Result?.Error?.Code);
        Assert.True(provider.PendingToken.IsCancellationRequested);
        Assert.False(coordinator.IsBusy);
        await coordinator.TranslateCapturedAsync(Word with { Text = "Mars" });
        provider.Pending.SetResult(new TranslationResult("Earth", "地球", "en", "zh", "test", 1, false));
        Assert.Equal("Mars", ui.Result?.RequestText);
        Assert.Equal(2, provider.Calls);
    }

    [Theory]
    [InlineData(CaptureEmptyReason.HigherPrivilege)]
    [InlineData(CaptureEmptyReason.Protected)]
    [InlineData(CaptureEmptyReason.SourceChanged)]
    [InlineData(CaptureEmptyReason.ReadTimeout)]
    [InlineData(CaptureEmptyReason.Unsupported)]
    public async Task ReasonSurvivesHotkeyAndCannotTriggerCopyOrTranslation(CaptureEmptyReason failure)
    {
        var ui = new TestUi { Selection = Word with { Text = "", Failure = failure } };
        using var provider = new FakeProvider();
        CaptureEmptyReason? shown = null;
        using var coordinator = new SelectionCoordinator(ui, ui, new TranslationService(provider), AppSettings.Default,
            captureEmptyHint: reason => shown = reason);
        await coordinator.HandleTriggerAsync(new TriggerEvent(TriggerKind.Hotkey, default, 32, "test", 1));
        Assert.Equal(failure, shown);
        Assert.Equal(0, ui.LoadingCount);
        Assert.Equal(0, provider.Calls);
        Assert.Empty(ui.Errors);
        Assert.False(coordinator.IsBusy);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EmptyReadonlyDocumentNeverRequestsAnUnrelatedClipboardCopy(bool clipboardEnabled)
    {
        var ui = new TestUi { Selection = Word with { Text = "", ReadOnlyHitRuntimeId = [2] } };
        using var provider = new FakeProvider();
        CaptureEmptyReason? shown = null;
        using var coordinator = new SelectionCoordinator(ui, ui, new TranslationService(provider),
            () => new AppSettings { ClipboardFallbackEnabled = clipboardEnabled }, captureEmptyHint: reason => shown = reason);
        await coordinator.HandleTriggerAsync(new TriggerEvent(TriggerKind.Hotkey, default, 32, "test", 1));
        Assert.Equal(CaptureEmptyReason.Unsupported, shown);
        Assert.Equal(0, provider.Calls);
        Assert.Empty(ui.Errors);
    }

    private sealed class StalledProvider : ITranslationProvider
    {
        public int Calls { get; private set; }
        public CancellationToken PendingToken { get; private set; }
        public TaskCompletionSource<TranslationResult> Pending { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<TranslationResult> TranslateAsync(TranslationRequest request, CancellationToken cancellationToken)
        {
            if (++Calls != 1) return Task.FromResult(new TranslationResult(request.Text, "火星", "en", "zh", "test", 1, false));
            PendingToken = cancellationToken;
            return Pending.Task;
        }

        public void Dispose() { }
    }

    private sealed class TestUi : ISelectionCapture, IResultPresenter
    {
        public event Action<TriggerEvent>? TriggerRaised { add { } remove { } }
        public CapturedSelection? Selection { get; init; }
        public Task<CapturedSelection> ReadSelectionAsync(TriggerEvent trigger, CancellationToken cancellationToken) =>
            Task.FromResult(Selection ?? throw new NotSupportedException());
        public Task<CapturedSelection> ReadViaClipboardAsync(CapturedSelection source, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public int LoadingCount { get; private set; }
        public TranslationResult? Result { get; private set; }
        public List<string> Errors { get; } = [];
        public void ShowLoading(string previewText, CapturedSelection source) => LoadingCount++;
        public void ShowCard(TranslationResult result, CapturedSelection source) => Result = result;
        public void ShowTransientError(string message) => Errors.Add(message);
        public void HideCard() => Result = null;
    }
}
