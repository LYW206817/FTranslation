using System.Net.WebSockets;

namespace FastTranslation.Server.Gateway;

internal interface ILiveTranslationConnector
{
    // 预连接的续期和取消必须读同一单调时钟。实际网络连接始终使用系统时钟。
    TimeProvider PreparationClock => TimeProvider.System;

    // 非空时只允许先完成网络握手；放行前不得发送 WebSocket 升级请求或鉴权头。
    Task<WebSocket> ConnectAsync(Uri endpoint, string apiKey, Task? allowUpgrade, CancellationToken ct);
}

internal sealed class LiveTranslationConnector : ILiveTranslationConnector
{
    public async Task<WebSocket> ConnectAsync(Uri endpoint, string apiKey, Task? allowUpgrade, CancellationToken ct)
    {
        var socket = new ClientWebSocket();
        try
        {
            socket.Options.SetRequestHeader("Authorization", "Bearer " + apiKey);
            if (allowUpgrade is null)
                await socket.ConnectAsync(endpoint, ct).ConfigureAwait(false);
            else
                await ConnectPreparedAsync(socket, endpoint, allowUpgrade, ct).ConfigureAwait(false);
            return socket;
        }
        catch
        {
            // 握手前尚未把所有权交给中继，失败也要释放底层连接。
            socket.Dispose();
            throw;
        }
    }

    private static async Task ConnectPreparedAsync(ClientWebSocket socket, Uri endpoint, Task allowUpgrade,
        CancellationToken ct)
    {
        // 专用处理器不复用已通过回调的连接。沿用系统代理和证书校验，在 TLS 完成后、HTTP 写入前等待。
        using var invoker = new HttpMessageInvoker(new SocketsHttpHandler
        {
            UseCookies = false,
            AllowAutoRedirect = false,
            PlaintextStreamFilter = async (context, cancellation) =>
            {
                // 若经系统代理，仅允许先建 CONNECT 隧道。携带模型鉴权的 Upgrade 仍必须等到确认。
                if (context.InitialRequestMessage.Method != HttpMethod.Connect)
                    await allowUpgrade.WaitAsync(cancellation).ConfigureAwait(false);
                return context.PlaintextStream;
            }
        });
        await socket.ConnectAsync(endpoint, invoker, ct).ConfigureAwait(false);
    }
}
