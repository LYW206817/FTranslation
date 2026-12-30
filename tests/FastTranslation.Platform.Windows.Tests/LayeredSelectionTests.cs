using System.Windows;
using FastTranslation.Core;
using Xunit;

namespace FastTranslation.Platform.Windows.Tests;

[Collection("WpfOverlay")]
public sealed class LayeredSelectionTests
{
    private static readonly Rect Surface = new(-1400, 68, 1280, 800);
    private static readonly ScreenPoint Point = new(-1300, 350);

    [Fact]
    public void OnlyCoincidentWebSurfacesCanShareAGesture()
    {
        Assert.True(UiaSelectionReader.SameSurface(Surface, Surface, Point));
        Assert.True(UiaSelectionReader.SameSurface(Surface, new(-1399, 68, 1279, 801), Point));
        Assert.False(UiaSelectionReader.SameSurface(Surface, new(-1400, 68, 520, 800), Point));
        Assert.False(UiaSelectionReader.SameSurface(Surface, new(-1308, 68, 1280, 800), Point));
        Assert.False(UiaSelectionReader.SameSurface(Surface, Surface, new(0, 400)));
        Assert.False(UiaSelectionReader.SameSurface(Surface, Rect.Empty, Point));
    }

    [Fact]
    public void BlankWebLayerAndUnderlyingDocumentRemainTwoDistinctIdentities()
    {
        var pending = new CapturedSelection("", [], Point, CaptureMethod.UiAutomation, "host", 70, [1, 8], false)
            { SourceProcessId = 123, ReadOnlyHitRuntimeId = [1, 5] };
        var ready = pending with { Text = "Earth example", Rects = [new(-1310, 340, 121, 26)] };
        Assert.True(WindowsSelectionCapture.MatchesOriginal(pending, ready));
        Assert.False(WindowsSelectionCapture.MatchesOriginal(pending, ready with { SourceElementRuntimeId = [1, 9] }));
        Assert.False(WindowsSelectionCapture.MatchesOriginal(pending, ready with { ReadOnlyHitRuntimeId = [1, 6] }));
        Assert.False(WindowsSelectionCapture.MatchesOriginal(pending, ready with { ReadOnlyHitRuntimeId = null }));
        Assert.False(WindowsSelectionCapture.CanCopyFrom(ready, ready));
        Assert.False((ready with { IsWritable = true }).CanWriteBack);
    }

    [Fact]
    public void ADetachedWebSurfaceCannotAdoptTheWindowNowUnderThePointer()
    {
        Assert.False(UiaSelectionReader.MatchesWindow(1, 2, 2));
        Assert.False(UiaSelectionReader.MatchesWindow(1, 1, 2));
        Assert.False(UiaSelectionReader.MatchesWindow(0, 0, 0));
        Assert.True(UiaSelectionReader.MatchesWindow(1, 1, 1));
        Assert.True(UiaSelectionReader.MatchesWindow(1, 1, 0));
    }

    [Fact]
    public void OldFrameNeverReadsOldTextAndANewFrameNeedsBothIdentities()
    {
        var pending = new UiaSelection("", [], 70, [1, 8], false) { ReadOnlyHitRuntimeId = [1, 5] };
        var first = UiaSelectionReader.ReadMatchingRange(pending, Point, [new(-1300, 200, 100, 24)],
            () => throw new InvalidOperationException("old text"));
        Assert.True(first.RequiresRangeRetry);
        Assert.Empty(first.Text);
        var next = UiaSelectionReader.ReadMatchingRange(pending, Point, [new(-1310, 340, 121, 26)], () => "Earth");
        Assert.True(UiaSelectionReader.SameElement(first, next));
        Assert.Equal(first.ReadOnlyHitRuntimeId, next.ReadOnlyHitRuntimeId);
        Assert.False(next.RequiresRangeRetry);
        Assert.Equal("Earth", next.Text);
        Assert.False(next.IsWritable);
        Assert.False(UiaSelectionReader.SameElement(first, next with { RuntimeId = [1, 10] }));
    }

    [Fact]
    public void FocusedDocumentKeepsProtectedStatusAndUsesActualLeafBounds()
    {
        var part = new UiaSelection("Earth", [new(-1310, 340, 56, 26)], 70, [1, 5], false);
        var whole = new UiaSelection("Earth example", [new(-1310, 340, 121, 26)], 70, [1, 8], false)
            { ReadOnlyHitRuntimeId = [1, 5] };
        var denied = new UiaSelection("", [], 0, null, false) { IsBlocked = true, Failure = CaptureEmptyReason.Protected };
        Assert.Same(denied, UiaSelectionReader.PreferCompleteSelection(null, denied, null));
        Assert.Same(denied, UiaSelectionReader.PreferCompleteSelection(part, denied, null));
        Assert.Same(whole, UiaSelectionReader.PreferCompleteSelection(part, whole, null));
        var other = whole with { Rects = [new(-1310, 410, 121, 26)] };
        Assert.Same(part, UiaSelectionReader.PreferCompleteSelection(part, other, null));
        Assert.Same(part, UiaSelectionReader.PreferCompleteSelection(part, whole with { Text = "Different" }, null));
    }

    [Fact]
    public async Task SwitchingPrivilegesWaitsForClipboardRecovery()
    {
        Assert.False(ClipboardService.HasPendingOperation);
        await ClipboardService.OperationGate.WaitAsync();
        try { Assert.True(ClipboardService.HasPendingOperation); }
        finally { ClipboardService.OperationGate.Release(); }
        Assert.False(ClipboardService.HasPendingOperation);
    }
}
