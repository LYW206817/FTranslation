using System.Net.WebSockets;

namespace FastTranslation.Server.Gateway;

internal sealed partial class DashScopeLiveTranslationGateway
{
    // 每轮最多准备一个传输连接。桌面停发音频时也会超时，不能一直占用套接字。
    private sealed class PreparedConnection : IAsyncDisposable
    {
        private static readonly TimeSpan MaxAge = TimeSpan.FromSeconds(12);
        private readonly TimeProvider _clock;
        private readonly long _created;
        private readonly TaskCompletionSource _allowUpgrade = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly CancellationTokenSource _timeout;
        private Task<WebSocket>? _connecting;

        internal PreparedConnection(ILiveTranslationConnector connector, Uri endpoint, string apiKey)
        {
            _clock = connector.PreparationClock;
            _created = _clock.GetTimestamp();
            _timeout = new CancellationTokenSource(SwitchTimeout, _clock);
            _connecting = connector.ConnectAsync(endpoint, apiKey, _allowUpgrade.Task, _timeout.Token);
        }

        // 慢链在连续送音时允许多等一会儿。停发仍在 2.5 秒内回收，绝不无限续期。
        internal bool KeepWarm()
        {
            var left = MaxAge - _clock.GetElapsedTime(_created);
            if (left <= TimeSpan.Zero || _timeout.IsCancellationRequested || _connecting!.IsCompleted) return false;
            _timeout.CancelAfter(left < SwitchTimeout ? left : SwitchTimeout);
            return true;
        }

        internal async Task<WebSocket?> ActivateAsync(CancellationToken ct)
        {
            // 预备期已经失败就走原连接流程。切换时才开始用正常的握手时限。
            ct.ThrowIfCancellationRequested();
            _timeout.CancelAfter(Timeout.InfiniteTimeSpan);
            if (_timeout.IsCancellationRequested || _connecting!.IsCompleted) return null;
            _allowUpgrade.SetResult();
            // 交接取消时立即回到原链。未交付的连接由 DisposeAsync 取消并回收，包括迟到的套接字。
            var socket = await _connecting.WaitAsync(ct).ConfigureAwait(false);
            _connecting = null;
            return socket;
        }

        public async ValueTask DisposeAsync()
        {
            using var timeout = _timeout;
            if (_connecting is null) return;
            await timeout.CancelAsync().ConfigureAwait(false);
            _allowUpgrade.TrySetCanceled();
            try
            {
                (await _connecting.ConfigureAwait(false)).Dispose();
            }
            catch (Exception ex) when (IsTransportFault(ex))
            {
                // 预备期取消或失败不改变原会话，不存在待结算的音频。
            }
        }
    }
}
