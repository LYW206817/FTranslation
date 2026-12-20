using System.Buffers;
using System.Text;
using System.Text.Json;

namespace FastTranslation.Server.Gateway;

public static partial class GatewayEndpoints
{
    private const int BodyChunkBytes = 8 * 1024;
    internal enum BodyReadStatus { Ok, TooLarge, TimedOut }

    private static async Task<(PreparedRequest Request, IResult? Error)> ReadRequestAsync(
        HttpContext context, GatewayRoute route, GatewayOptions gateway, GatewayDiagnostics diagnostics, CancellationToken ct)
    {
        var maxBytes = route == GatewayRoute.Chat ? gateway.MaxChatBodyBytes : gateway.MaxImageBodyBytes;
        var (body, status) = context.Request.ContentLength is { } declared && declared > maxBytes
            ? (null, BodyReadStatus.TooLarge)
            : await ReadBodyWithTimeoutAsync(context.Request.Body, maxBytes, gateway.BodyReadTimeoutSeconds, ct)
                .ConfigureAwait(false);
        if (status == BodyReadStatus.TooLarge)
        {
            return (default, Fail(diagnostics, StatusCodes.Status413PayloadTooLarge, "body_too_large"));
        }
        if (status == BodyReadStatus.TimedOut)
        {
            return (default, Fail(diagnostics, StatusCodes.Status408RequestTimeout, "body_timeout"));
        }
        if (ReadObject(body) is not { } root)
        {
            return (default, Fail(diagnostics, StatusCodes.Status400BadRequest, "body_invalid"));
        }

        return route switch
        {
            GatewayRoute.Chat => PrepareChat(root, gateway, diagnostics),
            GatewayRoute.Image => PrepareImage(root, gateway, diagnostics),
            GatewayRoute.Ocr => PrepareOcr(root, gateway, diagnostics),
            _ => throw new ArgumentOutOfRangeException(nameof(route)),
        };
    }

    private static JsonElement? ReadObject(string? body)
    {
        if (body is null)
        {
            return null;
        }

        try
        {
            // 翻译选项会在预留成功后才序列化；独立元素既能保留子节点，又无需克隆整张截图。
            var root = JsonElement.Parse(body, new JsonDocumentOptions { AllowDuplicateProperties = false });
            return root.ValueKind == JsonValueKind.Object ? root : null;
        }
        catch (JsonException)
        {
            // 格式错误和重复字段统一由入口返回 body_invalid，不向客户端回显请求内容。
            return null;
        }
    }

    /// <summary>
    /// 读请求体的核心逻辑，独立出来是为了能用一条慢速流直接测超时（TestServer 会先缓冲整包，
    /// 走 HTTP 测不到滴流）。
    /// </summary>
    internal static async Task<(string? Body, BodyReadStatus Status)> ReadBodyWithTimeoutAsync(
        Stream body,
        int maxBytes,
        int timeoutSeconds,
        CancellationToken ct)
    {
        // 不用 ReadToEnd：Content-Length 可以缺失（chunked），必须在读的过程中就截断，
        // 否则一个声明不了长度的大请求仍会把整份 body 读进内存。
        using var buffer = new MemoryStream();
        // v210: 慢速滴流能让一条请求占着并发名额近半小时，到点就放弃。
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (timeoutSeconds > 0)
        {
            timeout.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        }

        var chunk = ArrayPool<byte>.Shared.Rent(BodyChunkBytes);
        try
        {
            int read;
            while ((read = await body.ReadAsync(chunk.AsMemory(0, BodyChunkBytes), timeout.Token).ConfigureAwait(false)) > 0)
            {
                if (buffer.Length + read > maxBytes)
                {
                    return (null, BodyReadStatus.TooLarge);
                }
                buffer.Write(chunk, 0, read);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return (null, BodyReadStatus.TimedOut);
        }
        finally
        {
            // 缓冲区可能含用户正文或截图；超限、取消和超时也必须先清空再归还。
            ArrayPool<byte>.Shared.Return(chunk, clearArray: true);
        }

        if (buffer.Length == 0)
        {
            return (null, BodyReadStatus.Ok);
        }

        var text = Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
        return (string.IsNullOrWhiteSpace(text) ? null : text, BodyReadStatus.Ok);
    }
}
