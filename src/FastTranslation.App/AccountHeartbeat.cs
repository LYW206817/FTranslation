using System.IO;
using System.Security.Cryptography;
using System.Windows.Threading;
using FastTranslation.Core.Account;

namespace FastTranslation.App;

/// <summary>心跳跟随登录会话而非窗口可见性，收起到托盘仍在线。见 2026-12-17-admin-metrics.md。</summary>
internal sealed class AccountHeartbeat(AccountCoordinator account, AccountApiClient client) : IDisposable
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);
    private CancellationTokenSource? _running;
    private Task _loop = Task.CompletedTask;
    private long _generation;
    private bool _disposed;

    /// <summary>仅在 UI 线程处理最终会话；资料、套餐或令牌刷新不能另开一条心跳。</summary>
    public void SyncSession()
    {
        var generation = account.SessionGeneration;
        if (_disposed || _generation == generation) return;
        Stop();
        _generation = generation;
        if (!account.IsSignedIn) return;
        _running = new CancellationTokenSource();
        _loop = RunAsync(generation, _running.Token);
    }

    public void Dispose()
    {
        _disposed = true;
        Stop();
    }

    /// <summary>正常退出时停掉心跳，等待已在途的续签完成并保存，之后才能关闭账号连接。</summary>
    public Task StopForExitAsync()
    {
        Dispose();
        return _loop;
    }

    private void Stop()
    {
        _running?.Cancel();
        _running?.Dispose();
        _running = null;
    }

    private async Task RunAsync(long generation, CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested && generation == account.SessionGeneration)
            {
                string? token;
                try
                {
                    token = await account.GetHeartbeatAccessTokenAsync(cancellationToken);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
                {
                    // 续签保存到本机失败不能打断桌面业务，诊断只留异常类别。
                    App.Trace($"account heartbeat: {ex.GetType().Name}");
                    token = null;
                }
                if (generation != account.SessionGeneration || cancellationToken.IsCancellationRequested) return;

                // v223: 周期定时器在长挂起后可能紧接着再触发一次。只从本轮发送起等待一次，
                // 不补发错过的周期；先等请求完成再进入下一轮，既不并发，也不累加网络耗时。
                var next = WaitForNextAsync(cancellationToken);
                if (token is not null) await client.HeartbeatAsync(token, cancellationToken);
                await next;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // 登出、切号或应用退出，取消等待即结束，不发送会吊销其他设备的登出请求。
        }
    }

    private static async Task WaitForNextAsync(CancellationToken cancellationToken)
    {
        // 长挂起后线程池延时任务实测可能晚数秒。用托盘也在运行的窗口消息循环接收
        // 到期通知；先停表再放行，避免网络等待或恢复期间再积压一个 Tick。
        var due = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var timer = new DispatcherTimer { Interval = Interval };
        void OnTick(object? sender, EventArgs args)
        {
            timer.Stop();
            due.TrySetResult();
        }
        timer.Tick += OnTick;
        timer.Start();
        try
        {
            await due.Task.WaitAsync(cancellationToken);
        }
        finally
        {
            timer.Stop();
            timer.Tick -= OnTick;
        }
    }
}
