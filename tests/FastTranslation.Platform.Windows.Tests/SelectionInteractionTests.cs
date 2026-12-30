using System.Windows;
using FastTranslation.Core;
using Xunit;
using static FastTranslation.Platform.Windows.Tests.OverlayTestThread;

namespace FastTranslation.Platform.Windows.Tests;

[Collection("WpfOverlay")]
public sealed class SelectionInteractionTests
{
    [Fact]
    public void BrowserSelectionAcceptsBothEndsButNotAnUnrelatedSelection()
    {
        Rect[] lines = [new(12, 15, 200, 20), new(10, 40, 140, 20)];
        Assert.True(UiaSelectionReader.TouchesSelection(new(9, 24), lines));
        Assert.True(UiaSelectionReader.TouchesSelection(new(153, 48), lines));
        Assert.False(UiaSelectionReader.TouchesSelection(new(200, 48), lines));
        Assert.False(UiaSelectionReader.TouchesSelection(new(14, 100), lines));
        Assert.False(UiaSelectionReader.TouchesSelection(new(10, 8), [Rect.Empty, new(10, 8, 0, 12)]));
    }

    [Fact]
    public async Task TimeoutDiscardsLateUiaReadAndLeavesRoomForAnotherGesture()
    {
        var empty = CapturedSelection.Empty(default);
        var later = empty with { Text = "new" };
        using var release = new ManualResetEventSlim();
        var returned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var read = UiaReadBudget.RunAsync(12, () =>
            {
                release.Wait(TimeSpan.FromSeconds(8));
                returned.SetResult();
                return empty with { Text = "stale" };
            }, empty, CancellationToken.None);
            Assert.Same(empty, await read.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.False(returned.Task.IsCompleted);
            Assert.Same(later, await UiaReadBudget.RunAsync(12, () => later, empty, CancellationToken.None));
        }
        finally { release.Set(); }
        await returned.Task.WaitAsync(TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task HungApplicationCannotExhaustTheReadBudgetOfAnotherApplication()
    {
        var empty = CapturedSelection.Empty(default);
        var word = empty with { Text = "Earth" };
        using var release = new ManualResetEventSlim();
        CapturedSelection Stuck() { release.Wait(TimeSpan.FromSeconds(6)); return empty; }
        var first = UiaReadBudget.RunAsync(31, Stuck, empty, CancellationToken.None);
        var second = UiaReadBudget.RunAsync(31, Stuck, empty, CancellationToken.None);
        try
        {
            Assert.Same(empty, await UiaReadBudget.RunAsync(31, () => word, empty, CancellationToken.None));
            Assert.Same(word, await UiaReadBudget.RunAsync(32, () => word, empty, CancellationToken.None));
        }
        finally { release.Set(); }
        await Task.WhenAll(first, second);
    }

    [Fact]
    public void LateDocumentTextReplacesACaretButNotAnExistingSelection()
    {
        var caret = new UiaSelection("", [new Rect(10, 20, 1, 24)], 12, [2], false);
        var ready = new CapturedSelection("Earth", [new(10, 20, 70, 24)], new(11, 21),
            CaptureMethod.UiAutomation, "test", 12, [2], false) { ReadOnlyHitRuntimeId = [3] };
        CapturedSelection Prior(UiaSelection state)
        {
            var pending = UiaSelectionReader.PendingDocument(state, [3]);
            return ready with { Text = "", Rects = WindowsSelectionCapture.ToScreenRects(pending.Rects) };
        }
        Assert.True(WindowsSelectionCapture.MatchesOriginal(Prior(caret), ready));
        Assert.False(WindowsSelectionCapture.MatchesOriginal(Prior(caret with { Rects = [new(80, 20, 50, 24)] }), ready));
    }

    [Fact]
    public void LateReadOnlySelectionRequiresOriginalDocumentAndHitAndCannotCopy()
    {
        var original = CapturedSelection.Failed(new(1, 2), "browser", 55) with
        {
            SourceElementRuntimeId = [2, 3], ReadOnlyHitRuntimeId = [10, 11],
        };
        var fresh = original with { Text = "Earth" };
        Assert.True(WindowsSelectionCapture.MatchesOriginal(original, fresh));
        Assert.False(WindowsSelectionCapture.MatchesOriginal(original, fresh with { SourceElementRuntimeId = [3, 4] }));
        Assert.False(WindowsSelectionCapture.MatchesOriginal(original, fresh with { ReadOnlyHitRuntimeId = [4] }));
        Assert.False(WindowsSelectionCapture.MatchesOriginal(original, fresh with { ReadOnlyHitRuntimeId = null }));
        Assert.False(WindowsSelectionCapture.CanCopyFrom(original, fresh));
        Assert.False(fresh.CanWriteBack);
        Assert.False((fresh with { IsWritable = true }).CanWriteBack);
    }

    [Fact]
    public void ConflictingOrAbandonedRegistrationLeavesBothOldShortcutsInPlace()
    {
        RunInSta(() =>
        {
            using var selection = new HotkeyService();
            using var screenshot = new HotkeyService { IsAutoRepeatSuppressed = true };
            using var owner = new HotkeyService();
            using var probe = new HotkeyService();
            const string first = "Ctrl+Alt+Shift+F19";
            const string second = "Ctrl+Alt+Shift+F20";
            const string third = "Ctrl+Alt+Shift+F21";
            const string occupied = "Ctrl+Alt+Shift+F22";
            Assert.True(selection.Register(first));
            Assert.True(screenshot.Register(second));
            Assert.True(owner.Register(occupied));
            using (var pending = selection.Prepare(third))
            {
                Assert.NotNull(pending);
                Assert.False(probe.Register(third));
                Assert.Null(screenshot.Prepare(occupied));
                Assert.False(probe.Register(first));
                Assert.False(probe.Register(second));
            }
            Assert.True(screenshot.Register(third));
            Assert.True(screenshot.IsRegistered);
            Assert.True(probe.Register(second));
            Assert.False(probe.Register(third));
            Assert.False(probe.Register(first));
            Assert.True(screenshot.Register("Shift+Control+Alt+F21"));
            Assert.False(screenshot.Register("Ctrl+Alt+T+S"));
            Assert.False(probe.Register(third));
        });
    }

    [Fact]
    public void OldSettingsKeepScreenshotDefaultOrExistingChoice()
    {
        Assert.Equal("Ctrl+Alt+S", AppSettings.Default().ImageHotkey);
        Assert.Equal("Ctrl+Alt+S", new AppSettings { ImageHotkey = " " }.ImageHotkey);
        Assert.Equal("Alt+F9", new AppSettings { ImageHotkey = "Alt+F9" }.ImageHotkey);
    }
}
