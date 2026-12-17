using System.IO;
using System.Security.Cryptography;
using FastTranslation.Core.Account;

namespace FastTranslation.App;

/// <summary>心跳跟随登录会话而非窗口可见性，收起到托盘仍在线。见 2026-12-17-admin-metrics.md。</summary>
internal sealed class AccountHeartbeat(AccountCoordinator account, AccountApiClient client) : IDisposable
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);
    private CancellationTokenSource? _running;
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
        _ = RunAsync(generation, _running.Token);
    }

    public void Dispose()
    {
        _disposed = true;
        Stop();
    }

    private void Stop()
    {
        _running?.Cancel();
        _running?.Dispose();
        _running = null;
    }

    private async Task RunAsync(long generation, CancellationToken cancellationToken)
    {
        // 首次立即上报，后续串行等待，网络慢也不会并发发送。断网或旧服务器拒绝只等下一分钟。
        using var timer = new PeriodicTimer(Interval);
        try
        {
            do
            {
                try
                {
                    // 复用账号续签锁，不给一次性令牌轮换另套短超时。等待期间可能已切号。
                    var token = await account.GetAccessTokenAsync(cancellationToken);
                    if (generation != account.SessionGeneration || cancellationToken.IsCancellationRequested) return;
                    if (token is not null) await client.HeartbeatAsync(token, cancellationToken);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
                {
                    // 续签保存到本机失败不能打断桌面业务，诊断只留异常类别。
                    App.Trace($"account heartbeat: {ex.GetType().Name}");
                }
            }
            while (await timer.WaitForNextTickAsync(cancellationToken));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // 登出、切号或应用退出，取消等待即结束，不发送会吊销其他设备的登出请求。
        }
    }
}
