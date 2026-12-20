using System.Net.Sockets;
using System.Text.Json;
using FastTranslation.Core;

namespace FastTranslation.Providers.QwenMt;

public sealed class QwenMtImageOptions
{
    internal const string DefaultBaseUrl = "https://dashscope.aliyuncs.com/api/v1/services/aigc/image2image/image-synthesis";

    public string BaseUrl { get; init; } = DefaultBaseUrl;
    public string Model { get; init; } = "qwen-mt-image-2.0";
    public int TimeoutSeconds { get; init; } = 60;

    /// <summary>只有开发者网关需要（X-FT-Device）；DashScope 会忽略未知请求头。</summary>
    public IReadOnlyDictionary<string, string>? ExtraHeaders { get; init; }
}

/// <summary>
/// qwen-mt-image 同步适配器。协议事实（实测）：
/// - 同步端点 image2image/image-synthesis，成功即返回译后图 URL（JPG、与原图同尺寸、24 小时过期）
/// - input.image_url 直接接受 base64 data URI；oss:// 私有对象会被内容审核挡成 DataInspection 错误
/// - 需再用 GET 下载译后图字节；文档标 RPM=1，所以一次 429 只重试一次并退避
/// </summary>
public sealed class QwenMtImageTranslator : IImageTranslationProvider
{
    private readonly Func<string?>? _apiKeyAccessor;
    private readonly QwenMtImageOptions _options;
    private readonly QwenTransport _transport;

    public QwenMtImageTranslator(Func<string?> apiKeyAccessor, QwenMtImageOptions? options = null, HttpClient? http = null)
    {
        _apiKeyAccessor = apiKeyAccessor;
        _options = options ?? new QwenMtImageOptions();
        _transport = new QwenTransport(QwenEndpoint.Image, http, _options.TimeoutSeconds, _options.ExtraHeaders);
    }

    public async Task<ImageTranslationResult> TranslateImageAsync(ImageTranslationRequest request, CancellationToken cancellationToken)
    {
        var started = Environment.TickCount64;
        if (request.PngBytes is not { Length: > 0 })
        {
            return Fail(request, TranslationError.InvalidResponse("空图片"), started);
        }

        var apiKey = _apiKeyAccessor?.Invoke();
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            return Fail(request, TranslationError.Authentication(), started);
        }

        // 请求未指定模型时用 options 的默认模型，避免把空 model 发给上游。
        var effective = string.IsNullOrWhiteSpace(request.Model) ? request with { Model = _options.Model } : request;
        var (body, error) = await _transport.PostAsync(
            BuildUri(), apiKey, BuildPayload(effective), cancellationToken).ConfigureAwait(false);
        if (error is not null) return Fail(effective, error, started);
        if (!TryReadImageUrl(body, out var imageUrl))
            return Fail(effective, TranslationError.InvalidResponse("output.image_url 缺失"), started);

        return await DownloadAsync(effective, imageUrl, started, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>译后图在 OSS 上、24 小时过期，必须再 GET 一次拿字节；同一次用户操作复用同一个 HttpClient。</summary>
    private async Task<ImageTranslationResult> DownloadAsync(ImageTranslationRequest request, string imageUrl, long started, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await _transport.DownloadAsync(imageUrl, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return Fail(request, TranslationError.InvalidResponse($"图片下载失败({(int)response.StatusCode})"), started);
            }

            var jpeg = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            if (jpeg.Length == 0)
            {
                return Fail(request, TranslationError.InvalidResponse("图片下载为空"), started);
            }

            return new ImageTranslationResult(
                jpeg,
                request.SourceLanguage, request.TargetLanguage, request.Model,
                Environment.TickCount64 - started, imageUrl);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return Fail(request, TranslationError.Cancelled(), started);
        }
        catch (TaskCanceledException)
        {
            return Fail(request, TranslationError.Network("请求超时"), started);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or SocketException)
        {
            return Fail(request, TranslationError.Network(ex.Message), started);
        }
    }

    private string BuildUri() =>
        string.IsNullOrWhiteSpace(_options.BaseUrl) ? QwenMtImageOptions.DefaultBaseUrl : _options.BaseUrl.Trim();

    /// <summary>PNG 字节以 base64 data URI 塞进 input.image_url —— 实测可用，不需要先上传文件。</summary>
    internal static string BuildPayload(ImageTranslationRequest request)
    {
        var payload = new
        {
            model = request.Model,
            input = new
            {
                image_url = QwenImagePayload.PngDataUri(request.PngBytes),
                source_lang = request.SourceLanguage,
                target_lang = request.TargetLanguage,
            },
        };
        return JsonSerializer.Serialize(payload);
    }

    /// <summary>成功响应是 {"output":{"image_url":"http://...oss...jpg?Expires=...&Signature=..."},...}。</summary>
    internal static bool TryReadImageUrl(string? json, out string imageUrl) =>
        QwenImagePayload.TryReadOutput(json, static output =>
            output.TryGetProperty("image_url", out var url) && url.ValueKind == JsonValueKind.String
                ? url.GetString()
                : null, out imageUrl);

    private static ImageTranslationResult Fail(ImageTranslationRequest request, TranslationError error, long started) => new(
        Array.Empty<byte>(),
        request.SourceLanguage, request.TargetLanguage, request.Model,
        Environment.TickCount64 - started, string.Empty) { Error = error };

    public void Dispose() => _transport.Dispose();
}
