using FastTranslation.Core;

namespace FastTranslation.Platform.Windows;

/// <summary>只包裹无副作用的 UIA 查询。剪贴板恢复与输入发送必须始终留在受控会话内。</summary>
internal static class UiaReadBudget
{
    // UIA 的 COM 调用不能安全地中止。原线程返回之前始终占用名额，避免连续划选导致无限增线程。
    private static readonly Lock Gate = new();
    private static readonly List<Lease> Active = [];
    private const int PerSourceLimit = 2;
    private const int TotalLimit = 6;
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromMilliseconds(1500);
    private sealed class Lease(long source)
    {
        internal long Source { get; } = source;
        internal long Started { get; } = Environment.TickCount64;
        internal bool Expired => Environment.TickCount64 - Started >= ReadTimeout.TotalMilliseconds;
    }

    internal static Task<CapturedSelection> RunAsync(long window, Func<CapturedSelection> read,
        CapturedSelection unavailable, CancellationToken cancellationToken) =>
        RunAsync(window, read, unavailable, null, cancellationToken);

    internal static async Task<CapturedSelection> RunAsync(long window, Func<CapturedSelection> read,
        CapturedSelection unavailable, Func<CancellationToken, Task<CapturedSelection>>? isolated,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var pid = WindowPrivilege.ProcessId(window);
        var lease = new Lease(pid != 0 ? pid : -window);
        var recover = false;
        lock (Gate)
        {
            var full = Active.Count(x => x.Source == lease.Source) >= PerSourceLimit;
            if (full || Active.Count >= TotalLimit)
            {
                // 只救援新操作，绝不重放过期手势或排队等待槽位。普通并发高峰不启动进程。
                if (isolated is null || !Active.Any(x => (!full || x.Source == lease.Source) && x.Expired))
                    return unavailable;
                recover = true;
            }
            else Active.Add(lease);
        }

        if (recover)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(ReadTimeout);
            try { return await isolated!(deadline.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return unavailable; }
        }

        var pending = Task.Run(() =>
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                return read();
            }
            catch (Exception ex) when (UiaEditor.IsProviderError(ex)) { return unavailable; }
            finally { lock (Gate) Active.Remove(lease); }
        }, CancellationToken.None);
        try { return await pending.WaitAsync(ReadTimeout, cancellationToken).ConfigureAwait(false); }
        catch (TimeoutException)
        {
            WindowsSelectionCapture.Diag("UIA read timed out");
            return unavailable;
        }
    }
}
