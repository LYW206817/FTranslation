using System.Net.Sockets;
using System.Text;
using FastTranslation.Core;

namespace FastTranslation.Providers.QwenMt;

internal enum QwenEndpoint { Text, Ocr, Image }

/// <summary>三种百炼请求共用发送策略；重试状态只属于单次调用，不能跨并发请求共享。</summary>
internal sealed class QwenTransport(
    QwenEndpoint endpoint,
    HttpClient? http,
    int timeoutSeconds,
    IReadOnlyDictionary<string, string>? headers) : IDisposable
{
    private const int MaxAttempts = 2;
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(400);

    // 网关会复用已经发过请求的客户端。只有自建实例可以设置超时和释放。
    private readonly bool _ownsHttp = http is null;
    private readonly HttpClient _http = http ?? new HttpClient { Timeout = TimeSpan.FromSeconds(timeoutSeconds) };

    internal Task<(string? Body, TranslationError? Error)> PostAsync(
        string uri, string apiKey, string payload, CancellationToken ct) =>
        PostAsync(uri, apiKey, payload, TranslationWorkload.Screenshot, ReadBodyAsync, ct);

    internal async Task<(T? Value, TranslationError? Error)> PostAsync<T>(
        string uri, string apiKey, string payload, TranslationWorkload workload,
        Func<HttpResponseMessage, CancellationToken, Task<T>> readSuccessAsync, CancellationToken ct)
    {
        // OCR 仍由 HttpClient 缓冲整个响应。文本需要从流中解析用量，图片仅等响应头。
        var completion = endpoint == QwenEndpoint.Ocr
            ? HttpCompletionOption.ResponseContentRead
            : HttpCompletionOption.ResponseHeadersRead;
        var previousAttemptUnconfirmed = false;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, uri);
                SetHeaders(request, apiKey, workload);
                request.Content = new StringContent(payload, Encoding.UTF8, "application/json");
                using var response = await _http.SendAsync(request, completion, ct).ConfigureAwait(false);

                // 网关回执优先于 HTTP 状态和额度：已经受理的操作不能误走自带 Key 再付一次。
                if (GatewayRequestOutcome.Read(response, headers, previousAttemptUnconfirmed) is { } unavailable)
                    return (default, unavailable);
                if (response.IsSuccessStatusCode)
                    return (await readSuccessAsync(response, ct).ConfigureAwait(false), null);

                var body = await ReadBodyAsync(response, ct).ConfigureAwait(false);
                var error = QwenResponseError.Classify((int)response.StatusCode, body, includeDetails: endpoint != QwenEndpoint.Text);
                if (attempt >= MaxAttempts || error.Code != TranslationErrorCode.RateLimited) return (default, error);
                await Task.Delay(RetryDelay, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return (default, TranslationError.Cancelled());
            }
            catch (Exception ex) when (ex is TaskCanceledException or HttpRequestException or IOException or SocketException)
            {
                var timeout = ex is TaskCanceledException;
                var error = GatewayRequestOutcome.TransportFailure(headers, timeout ? "请求超时" : ex.Message,
                    timeout || previousAttemptUnconfirmed ? null : ex);
                if (attempt >= MaxAttempts || !CanRetry(ex)) return (default, error);
                previousAttemptUnconfirmed = error.Code == TranslationErrorCode.GatewayResultUnavailable;
                await Task.Delay(RetryDelay, ct).ConfigureAwait(false);
            }
        }
    }

    // 译图下载是独立的 GET；不能附带凭据，也不能因下载失败重发生成图片的 POST。
    internal Task<HttpResponseMessage> DownloadAsync(string url, CancellationToken ct) => _http.GetAsync(url, ct);

    public void Dispose()
    {
        if (_ownsHttp) _http.Dispose();
    }

    // 文本不等第二次拒连或域名解析失败；两条截图链路和超时仍允许重试一次。
    private bool CanRetry(Exception failure) =>
        failure is TaskCanceledException || endpoint != QwenEndpoint.Text || !GatewayRequestOutcome.IsSocketUnreachable(failure);

    private void SetHeaders(HttpRequestMessage request, string apiKey, TranslationWorkload workload)
    {
        // 每次重试都新建请求，但沿用同一次操作的标识。绝不修改共享客户端的默认头。
        request.Headers.TryAddWithoutValidation("Authorization", $"Bearer {apiKey}");
        if (headers is null) return;
        foreach (var header in headers)
            request.Headers.TryAddWithoutValidation(header.Key, header.Value);

        // v248：只有自建网关的聊天接口需要业务分类；直连和截图专用端点均不发送。
        if (endpoint == QwenEndpoint.Text && GatewayRequestOutcome.IsGateway(headers) && workload != TranslationWorkload.Text)
            request.Headers.Add("X-FT-Workload", workload == TranslationWorkload.Document ? "document" : "screenshot");
    }

    private static async Task<string> ReadBodyAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try { return await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false); }
        catch
        {
            // 已收到响应，正文不可读时仍按状态码或图文缺字段处理，不把读正文失败误判成需要重发。
            return string.Empty;
        }
    }
}
