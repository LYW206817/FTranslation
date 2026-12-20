using FastTranslation.Server.Gateway;
using Xunit;

namespace FastTranslation.Server.Tests;

public sealed class GatewayPoolTests
{
    [Fact]
    public void Default_pools_admit_their_own_users_without_consuming_each_others_capacity()
    {
        var pools = new GatewayRequestCapacity(new GatewayOptions());
        var users = Enumerable.Range(0, 33).Select(_ => Guid.NewGuid()).ToArray();

        CheckLimits(pools.Text, 1, 32);
        CheckLimits(pools.Screenshot, 2, 4);
        CheckLimits(pools.Document, 4, 8);
        CheckLimits(pools.Speech, 1, 5);

        void CheckLimits(GatewayPool pool, int perAccount, int total)
        {
            for (var i = 0; i < total; i++)
                Assert.Equal(PoolAdmission.Entered, pool.TryEnter(users[i / perAccount]));
            Assert.Equal(PoolAdmission.AccountBusy, pool.TryEnter(users[0]));
            Assert.Equal(PoolAdmission.Full, pool.TryEnter(users[^1]));
            pool.Exit(users[^1]);
            Assert.Equal(PoolAdmission.Full, pool.TryEnter(users[^1]));
            pool.Exit(users[0]);
            Assert.Equal(PoolAdmission.Entered, pool.TryEnter(users[^1]));
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Disabling_the_account_limit_does_not_disable_site_protection(int perUser)
    {
        var pool = new GatewayPool(perUser, 2);
        var user = Guid.NewGuid();
        Assert.Equal(PoolAdmission.Entered, pool.TryEnter(user));
        Assert.Equal(PoolAdmission.Entered, pool.TryEnter(user));
        Assert.Equal(PoolAdmission.Full, pool.TryEnter(user));
        pool.Exit(user);
        Assert.Equal(PoolAdmission.Entered, pool.TryEnter(user));
    }

    [Fact]
    public async Task Waiting_is_bounded_per_account_and_fifo_across_accounts()
    {
        var pool = new GatewayPool(1, 1, queueLimit: 2, waitSeconds: 5);
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var third = Guid.NewGuid();
        Assert.Equal(PoolAdmission.Entered, pool.TryEnter(first));
        var next = pool.EnterAsync(second, CancellationToken.None);
        Assert.Equal(PoolAdmission.AccountBusy, await pool.EnterAsync(second, CancellationToken.None));
        var last = pool.EnterAsync(third, CancellationToken.None);
        Assert.Equal(PoolAdmission.Full, await pool.EnterAsync(Guid.NewGuid(), CancellationToken.None));

        pool.Exit(first);
        Assert.Equal(PoolAdmission.Entered, await next);
        Assert.False(last.IsCompleted);
        Assert.Equal(PoolAdmission.Full, pool.TryEnter(first));
        pool.Exit(second);
        Assert.Equal(PoolAdmission.Entered, await last);
        pool.Exit(third);
        Assert.Equal(PoolAdmission.Entered, pool.TryEnter(first));
    }

    [Fact]
    public async Task Cancelling_a_waiter_frees_its_account_and_place_but_not_an_active_slot()
    {
        var pool = new GatewayPool(1, 1, queueLimit: 1, waitSeconds: 5);
        var active = Guid.NewGuid();
        var waiting = Guid.NewGuid();
        Assert.Equal(PoolAdmission.Entered, pool.TryEnter(active));
        using var cancelled = new CancellationTokenSource();
        var queued = pool.EnterAsync(waiting, cancelled.Token).AsTask();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued);
        Assert.Equal(PoolAdmission.Full, pool.TryEnter(waiting));

        var retry = pool.EnterAsync(waiting, CancellationToken.None);
        Assert.False(retry.IsCompleted);
        pool.Exit(active);
        Assert.Equal(PoolAdmission.Entered, await retry);
    }

    [Fact]
    public async Task A_timeout_returns_busy_and_allows_the_same_account_to_retry()
    {
        var pool = new GatewayPool(1, 1, queueLimit: 1, waitSeconds: 1);
        var active = Guid.NewGuid();
        var waiting = Guid.NewGuid();
        Assert.Equal(PoolAdmission.Entered, pool.TryEnter(active));
        var request = pool.EnterAsync(waiting, CancellationToken.None);
        Assert.False(request.IsCompleted);
        Assert.Equal(PoolAdmission.Full, await request);
        pool.Exit(active);
        Assert.Equal(PoolAdmission.Entered, pool.TryEnter(waiting));
    }

    [Fact]
    public async Task Cancellation_racing_a_handoff_never_loses_or_duplicates_capacity()
    {
        var pool = new GatewayPool(1, 1, queueLimit: 1, waitSeconds: 5);
        var first = Guid.NewGuid();
        var other = Guid.NewGuid();
        for (var i = 0; i < 100; i++)
        {
            Assert.Equal(PoolAdmission.Entered, pool.TryEnter(first));
            using var cancelled = new CancellationTokenSource();
            var queued = pool.EnterAsync(other, cancelled.Token).AsTask();
            await Task.WhenAll(Task.Run(cancelled.Cancel), Task.Run(() => pool.Exit(first)));
            try
            {
                Assert.Equal(PoolAdmission.Entered, await queued);
                Assert.Equal(PoolAdmission.Full, pool.TryEnter(first));
                pool.Exit(other);
            }
            catch (OperationCanceledException) when (cancelled.IsCancellationRequested)
            {
                // 取消先拿到锁，没有席位需要归还。
            }
            Assert.Equal(PoolAdmission.Entered, pool.TryEnter(other));
            Assert.Equal(PoolAdmission.Full, pool.TryEnter(first));
            pool.Exit(other);
        }
    }

    [Fact]
    public void Races_never_overbook_a_pool_or_strand_a_rejected_account()
    {
        var pool = new GatewayPool(2, 7);
        var users = Enumerable.Range(0, 10).Select(_ => Guid.NewGuid()).ToArray();
        var requests = Enumerable.Range(0, 100).Select(i => users[i % users.Length]).ToArray();
        var admitted = requests.AsParallel().Where(u => pool.TryEnter(u) == PoolAdmission.Entered).ToArray();
        Assert.Equal(7, admitted.Length);
        Assert.All(admitted.GroupBy(u => u), g => Assert.InRange(g.Count(), 1, 2));
        Parallel.ForEach(admitted, pool.Exit);
        foreach (var u in users.Take(7)) Assert.Equal(PoolAdmission.Entered, pool.TryEnter(u));
    }
}
