namespace FastTranslation.Server.Gateway;

/// <summary>单进程的在途业务名额。各池独立，不拆分账号的套餐、去重键和每分钟限频。</summary>
internal sealed class GatewayRequestCapacity(GatewayOptions options)
{
    public GatewayPool Text { get; } = new(options.MaxConcurrentPerUser, options.MaxConcurrentRequests);
    public GatewayPool Screenshot { get; } = new(options.MaxConcurrentScreenshotRequestsPerUser,
        options.MaxConcurrentScreenshotRequests, options.ScreenshotQueueLimit, options.ScreenshotQueueTimeoutSeconds);
    public GatewayPool Document { get; } = new(options.MaxConcurrentDocumentRequestsPerUser, options.MaxConcurrentDocumentRequests);
    public GatewayPool Speech { get; } = new(options.Speech.MaxConcurrentSessionsPerUser, options.Speech.MaxConcurrentSessions);
}

internal enum PoolAdmission { Entered, AccountBusy, Full }

/// <summary>单个业务池。只允许配置了等待上限的业务在全站满时排队。</summary>
internal sealed class GatewayPool(int perUser, int total, int queueLimit = 0, int waitSeconds = 0)
{
    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, int> _owned = [];
    private readonly LinkedList<Waiter> _waiting = [];
    private readonly int _limit = Math.Max(1, total);
    private int _count;

    public PoolAdmission TryEnter(Guid userId)
    {
        lock (_gate) return TryEnterCore(userId);
    }

    public ValueTask<PoolAdmission> EnterAsync(Guid userId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        LinkedListNode<Waiter> node;
        lock (_gate)
        {
            var admission = TryEnterCore(userId);
            if (admission != PoolAdmission.Full || _waiting.Count >= queueLimit || waitSeconds <= 0)
                return ValueTask.FromResult(admission);

            // v248：排队也占账号名额，避免同一人塞满队列。等候期间不读请求体、不预扣、不占全站执行位。
            _owned[userId] = _owned.GetValueOrDefault(userId) + 1;
            node = _waiting.AddLast(new Waiter(userId));
        }
        return WaitForTurnAsync(node, ct);
    }

    public void Exit(Guid userId)
    {
        lock (_gate)
        {
            if (!ReleaseOwner(userId)) return;
            if (_waiting.First is not { } first)
            {
                _count--;
                return;
            }
            // 在同一把锁下直接移交名额，不能让新请求插队。续体异步执行，不在锁内读图或访问数据库。
            _waiting.RemoveFirst();
            first.Value.Ready.SetResult(PoolAdmission.Entered);
        }
    }

    private PoolAdmission TryEnterCore(Guid userId)
    {
        var owned = _owned.GetValueOrDefault(userId);
        if (perUser > 0 && owned >= perUser) return PoolAdmission.AccountBusy;
        if (_count >= _limit) return PoolAdmission.Full;
        _owned[userId] = owned + 1;
        _count++;
        return PoolAdmission.Entered;
    }

    private async ValueTask<PoolAdmission> WaitForTurnAsync(LinkedListNode<Waiter> node, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(waitSeconds));
        using var registration = timeout.Token.Register(() =>
        {
            lock (_gate)
            {
                // 已移交时由入口的 finally 释放。取消和发放只能有一方摘掉节点，不能双退或漏退。
                if (node.List is null) return;
                _waiting.Remove(node);
                ReleaseOwner(node.Value.UserId);
                node.Value.Ready.SetResult(PoolAdmission.Full);
            }
        });
        var admission = await node.Value.Ready.Task.ConfigureAwait(false);
        if (admission != PoolAdmission.Entered) ct.ThrowIfCancellationRequested();
        return admission;
    }

    private bool ReleaseOwner(Guid userId)
    {
        if (!_owned.TryGetValue(userId, out var owned)) return false;
        if (owned == 1) _owned.Remove(userId);
        else _owned[userId] = owned - 1;
        return true;
    }

    private sealed record Waiter(Guid UserId)
    {
        public TaskCompletionSource<PoolAdmission> Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
