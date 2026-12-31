using System.Windows.Threading;
using FastTranslation.App;
using FastTranslation.Core;
using Xunit;
using static FastTranslation.Platform.Windows.Tests.OverlayTestThread;

namespace FastTranslation.Platform.Windows.Tests;

[Collection("WpfOverlay")]
public sealed class UpdateCoordinatorTests
{
    private static readonly UpdateManifest NewVersion = new(
        ReleaseVersion.Parse("9.0.0"), "https://example.invalid/test.exe", new string('0', 64), 1, "");

    [Fact]
    public void Start_ChecksInBackgroundWithoutWaitingForFirstWindow()
    {
        RunInSta(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            using var started = new ManualResetEventSlim();
            var checkedOnUi = false;
            using var updates = new UpdateCoordinator(dispatcher, (_, _) => { }, _ => { }, () => { }, _ =>
            {
                checkedOnUi = dispatcher.CheckAccess();
                started.Set();
                return Task.FromResult(new UpdateCheckResult(UpdateCheckStatus.UpToDate, null, ""));
            }, _ => { });
            updates.Start();
            Assert.True(started.Wait(TimeSpan.FromSeconds(2)), "Startup did not start a background update check.");
            Assert.False(checkedOnUi);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Start_FastResultWaitsForFirstRenderAndIsDiscardedOnExit(bool exit)
    {
        OnDispatcher(async () =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var offers = new List<UpdateManifest>();
            var checks = 0;
            using var updates = new UpdateCoordinator(dispatcher,
                (manifest, _) => offers.Add(manifest), _ => { }, () => { }, _ =>
                {
                    Interlocked.Increment(ref checks);
                    return Task.FromResult(new UpdateCheckResult(UpdateCheckStatus.Available, NewVersion, ""));
                }, _ => received.TrySetResult());
            updates.Start();
            await received.Task;
            Assert.Empty(offers);
            var joined = updates.CheckAsync(interactive: true);
            Assert.False(joined.IsCompleted);
            if (exit) updates.Dispose();
            updates.FirstWindowRendered();
            updates.FirstWindowRendered();
            await joined;
            updates.Start();
            Assert.Equal(1, checks);
            if (exit) Assert.Empty(offers);
            else Assert.Equal(NewVersion, Assert.Single(offers));
        });
    }

    [Theory]
    [InlineData(UpdateCheckStatus.UpToDate, false)]
    [InlineData(UpdateCheckStatus.Failed, false)]
    [InlineData(UpdateCheckStatus.UpToDate, true)]
    [InlineData(UpdateCheckStatus.Failed, true)]
    public void ManualCheck_JoinsStartupAndOnlyShowsOneNotice(UpdateCheckStatus status, bool manual)
    {
        OnDispatcher(async () =>
        {
            var pending = new TaskCompletionSource<UpdateCheckResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            var notifications = new List<UpdateCheckNotice>();
            var checks = 0;
            using var updates = new UpdateCoordinator(Dispatcher.CurrentDispatcher, (_, _) => { },
                notifications.Add, () => { }, _ =>
                {
                    Interlocked.Increment(ref checks);
                    return pending.Task;
                }, _ => { });
            updates.Start();
            updates.FirstWindowRendered();
            var check = updates.CheckAsync(interactive: manual);
            Assert.Same(check, updates.CheckAsync(interactive: false));
            pending.SetResult(new UpdateCheckResult(status, null, ""));
            await check;
            Assert.Equal(1, checks);
            if (!manual) Assert.Empty(notifications);
            else Assert.Equal(status == UpdateCheckStatus.UpToDate
                ? UpdateCheckNotice.UpToDate(UpdateCoordinator.CurrentVersion)
                : UpdateCheckNotice.Failed(UpdateChannel.ReleasesPageUrl), Assert.Single(notifications));
        });
    }

    [Fact]
    public void Dispose_IgnoresLateResultsAndSubsequentRequests()
    {
        OnDispatcher(async () =>
        {
            var pending = new TaskCompletionSource<UpdateCheckResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            var callbacks = 0;
            using var updates = new UpdateCoordinator(Dispatcher.CurrentDispatcher, (_, _) => callbacks++,
                _ => callbacks++, () => { }, _ => pending.Task, _ => { });
            updates.Start();
            updates.FirstWindowRendered();
            var check = updates.CheckAsync(interactive: true);
            updates.Dispose();
            pending.SetResult(new UpdateCheckResult(UpdateCheckStatus.Available, NewVersion, ""));
            await check;
            await updates.CheckAsync(interactive: true);
            Assert.Equal(0, callbacks);
        });
    }

    private static void OnDispatcher(Func<Task> verify)
    {
        RunInSta(() =>
        {
            var frame = new DispatcherFrame();
            var operation = Dispatcher.CurrentDispatcher.InvokeAsync(async () =>
            {
                try { await verify().WaitAsync(TimeSpan.FromSeconds(5)); }
                finally { frame.Continue = false; }
            });
            Dispatcher.PushFrame(frame);
            operation.Task.Unwrap().GetAwaiter().GetResult();
        });
    }
}
