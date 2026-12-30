using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using FastTranslation.Core;
using Xunit;

namespace FastTranslation.Platform.Windows.Tests;

[Collection("WpfOverlay")]
public sealed class SelectionRecoveryTests
{
    [Fact]
    public void ReusedHandleWithAnotherProcessIsNotTheSameSelection()
    {
        var original = CapturedSelection.Failed(new(10, 20), "Orca", 33)
            with { SourceElementRuntimeId = [1, 2] };
        var reused = original with { SourceProcessName = "browser" };
        Assert.False(WindowsSelectionCapture.MatchesOriginal(original, reused));
        Assert.False(WindowsSelectionCapture.CanCopyFrom(original, reused));
        Assert.True(WindowsSelectionCapture.MatchesOriginal(original, original with { SourceProcessName = "ORCA" }));
    }

    [Fact]
    public void SameNameAndHandleStillRequireTheSamePid()
    {
        var initial = CapturedSelection.Failed(new(5, 6), "Orca", 10)
            with { SourceElementRuntimeId = [2], SourceProcessId = 71 };
        Assert.False(WindowsSelectionCapture.MatchesOriginal(initial, initial with { SourceProcessId = 72 }));
        Assert.False(WindowsSelectionCapture.MatchesOriginal(initial, initial with { SourceProcessId = 0 }));
        Assert.True(WindowsSelectionCapture.MatchesOriginal(initial, initial));
    }

    [Fact]
    public void AStaleTargetNeverReadsTheNewOwner()
    {
        var query = new SelectionQuery(default, 0, (uint)Environment.ProcessId, "test");
        var result = WindowsSelectionCapture.ReadQuery(new UiaSelectionReader(), query, CancellationToken.None);
        Assert.Equal(CaptureEmptyReason.SourceChanged, result.Failure);
        Assert.Empty(result.Text);
        Assert.False(result.CanWriteBack);
    }

    [Fact]
    public void IntegrityChecksDistinguishUnknownHigherAndElevatedTargets()
    {
        Assert.Equal(WindowAccess.Unknown, WindowPrivilege.Classify(0x2000, null));
        Assert.Equal(WindowAccess.Unknown, WindowPrivilege.Classify(null, 0x3000));
        Assert.Equal(WindowAccess.Higher, WindowPrivilege.Classify(0x2000, 0x3000));
        Assert.Equal(WindowAccess.Higher, WindowPrivilege.Classify(0x3000, 0x4000));
        Assert.Equal(WindowAccess.Normal, WindowPrivilege.Classify(0x3000, 0x2000));
        Assert.Equal(WindowAccess.Elevated, WindowPrivilege.Classify(0x3000, 0x3000));
        var self = (uint)Environment.ProcessId;
        Assert.True(WindowPrivilege.IsSameUser(self));
        Assert.Equal(WindowPrivilege.IsElevated ? WindowAccess.Elevated : WindowAccess.Normal, WindowPrivilege.Inspect(self));
        Assert.Equal(WindowAccess.Unknown, WindowPrivilege.Inspect(0));
    }

    [Fact]
    public void SameLevelAdministratorCanReadButNeverRequestsSimulatedCopy()
    {
        Assert.Null(WindowsSelectionCapture.ReadRestriction(WindowAccess.Elevated, false));
        Assert.Null(WindowsSelectionCapture.ReadRestriction(WindowAccess.Normal, true));
        Assert.Null(WindowsSelectionCapture.ReadRestriction(WindowAccess.Unknown, false));
        Assert.Equal(CaptureEmptyReason.Unsupported, WindowsSelectionCapture.ReadRestriction(WindowAccess.Elevated, true));
        Assert.Equal(CaptureEmptyReason.Unsupported, WindowsSelectionCapture.ReadRestriction(WindowAccess.Unknown, true));
        Assert.Equal(CaptureEmptyReason.HigherPrivilege, WindowsSelectionCapture.ReadRestriction(WindowAccess.Higher, false));
        Assert.Equal(CaptureEmptyReason.HigherPrivilege, WindowsSelectionCapture.ReadRestriction(WindowAccess.Higher, true));
    }

    [Fact]
    public void HealthIgnoresIdleDragsAndLockScreenAndRecoversAfterTwoMissingCallbacks()
    {
        var health = new MouseHookHealth();
        Assert.False(health.ShouldRearm(new(0, 0), 10, false));
        Assert.False(health.ShouldRearm(new(5, 5), 10, false));
        Assert.False(health.ShouldRearm(new(9, 8), 11, false));
        Assert.False(health.ShouldRearm(new(5, 5), 11, true));
        Assert.False(health.ShouldRearm(new(9, 8), 11, true));
        Assert.False(health.ShouldRearm(null, 11, false));
        Assert.False(health.ShouldRearm(new(5, 5), 11, false));
        for (var i = 0; i < 10; i++) Assert.False(health.ShouldRearm(new(5, 5), 11, false));
        Assert.False(health.ShouldRearm(new(1, 1), 11, false));
        Assert.True(health.ShouldRearm(new(2, 1), 11, false));
        Assert.False(health.ShouldRearm(new(3, 1), 12, false));
        Assert.False(health.ShouldRearm(new(4, 1), 13, false));
    }

    [Fact]
    public async Task StalledReadsPermitOnlyAFreshBoundedRecovery()
    {
        var failed = CapturedSelection.Empty(default) with { Failure = CaptureEmptyReason.ReadTimeout };
        var recovered = failed with { Text = "fresh", Failure = null };
        using var release = new ManualResetEventSlim();
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = 0;
        var retries = 0;
        CapturedSelection Stalled()
        {
            try { release.Wait(TimeSpan.FromSeconds(10)); return recovered with { Text = "old" }; }
            finally { if (Interlocked.Increment(ref finished) == 2) exited.TrySetResult(); }
        }
        Task<CapturedSelection> Probe(CancellationToken ct)
        {
            Assert.True(ct.CanBeCanceled);
            retries++;
            return Task.FromResult(recovered);
        }

        var a = UiaReadBudget.RunAsync(105, Stalled, failed, CancellationToken.None);
        var b = UiaReadBudget.RunAsync(105, Stalled, failed, CancellationToken.None);
        try
        {
            Assert.Same(failed, await UiaReadBudget.RunAsync(105, () => recovered, failed, Probe, CancellationToken.None));
            Assert.Same(failed, await a);
            Assert.Same(failed, await b);
            Assert.Equal(0, retries);
            Assert.Same(recovered, await UiaReadBudget.RunAsync(105, () => failed, failed, Probe, CancellationToken.None));
            Assert.Equal(1, retries);
            Assert.Same(recovered, await UiaReadBudget.RunAsync(106, () => recovered, failed, Probe, CancellationToken.None));
            using var canceled = new CancellationTokenSource();
            canceled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                UiaReadBudget.RunAsync(105, () => failed, failed, Probe, canceled.Token));
            Assert.Equal(1, retries);
        }
        finally { release.Set(); }
        await exited.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public void MultiNodeWebViewNeedsReadonlyRangeAndMatchingGeometry()
    {
        var part = new UiaSelection("Home", [new Rect(20, 30, 40, 20)], 34, [3], false);
        var all = new UiaSelection("Home page", [new Rect(20, 30, 95, 20)], 34, [4], false)
            { ReadOnlyHitRuntimeId = [3] };
        var pt = new ScreenPoint(23, 42);
        Assert.Same(all, UiaSelectionReader.PreferCompleteSelection(part, all, pt));
        Assert.Same(part, UiaSelectionReader.PreferCompleteSelection(part, all with { IsWritable = true }, pt));
        Assert.Same(part, UiaSelectionReader.PreferCompleteSelection(part, all with { SourceWindowHandle = 35 }, pt));
        Assert.Same(part, UiaSelectionReader.PreferCompleteSelection(part, all with { ReadOnlyHitRuntimeId = null }, pt));
        Assert.Same(part, UiaSelectionReader.PreferCompleteSelection(part, all with { Text = "Another word" }, pt));
        Assert.Same(part, UiaSelectionReader.PreferCompleteSelection(part, all, new(100, 100)));
        Assert.Same(part, UiaSelectionReader.PreferCompleteSelection(part, all with { Rects = [] }, pt));
    }

    [Fact]
    public async Task AdministratorLaunchIsExplicitAndCancelLeavesTheParentAlive()
    {
        const string exe = @"C:\Apps\FastTranslation.exe";
        var calls = 0;
        Process? Cancel(ProcessStartInfo start)
        {
            calls++;
            Assert.Equal(exe, start.FileName);
            Assert.Equal("runas", start.Verb);
            Assert.True(start.UseShellExecute);
            Assert.Equal(3, start.ArgumentList.Count);
            Assert.Equal("--elevated-once", start.ArgumentList[0]);
            Assert.True(Guid.TryParseExact(start.ArgumentList[2], "N", out _));
            throw new Win32Exception(1223);
        }
        Assert.Equal(ElevationResult.Busy, await ElevationHandoff.RequestAsync(exe, () => false, Cancel));
        Assert.Equal(ElevationResult.Failed, await ElevationHandoff.RequestAsync("other.exe", () => true, Cancel));
        Assert.Equal(0, calls);
        Assert.Equal(ElevationResult.Canceled, await ElevationHandoff.RequestAsync(exe, () => true, Cancel));
        Assert.Equal(1, calls);
        Assert.True(ElevationHandoff.CanStart([]));
        Assert.True(ElevationHandoff.CanStart(["--autostart"]));
        Assert.False(ElevationHandoff.CanStart(["--elevated-once"]));
        Assert.False(ElevationHandoff.CanStart(["--elevated-once", "0", "invalid"]));
    }

    [Fact]
    public void ShutdownCannotRearmAnOldHook()
    {
        using var monitor = new LowLevelMouseMonitor();
        monitor.Dispose();
        Assert.Throws<ObjectDisposedException>(monitor.Start);
    }
}
