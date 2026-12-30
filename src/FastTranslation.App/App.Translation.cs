using System.IO;
using System.Net.Http;
using FastTranslation.Core;
using FastTranslation.Core.Documents;
using FastTranslation.Core.Lexicon;
using FastTranslation.Platform.Windows;
using FastTranslation.Providers.QwenMt;

namespace FastTranslation.App;

public partial class App
{
    private TranslationService? _translation;
    private HttpClient? _gatewayHttp;
    private GatewayTranslationProvider? _textProvider;

    // v67: 网关能不能用只由后台探测决定（见 GatewayHealth）。原来的做法是「60 秒内别碰网关」，
    // 窗口一过，下一次翻译就当场去连一个没人监听的端口——在带过滤驱动/代理的机器上这类连接要
    // 两秒才拿到 RST，而它发生在 provider 计时之外，用户看到「100 多毫秒」却实际等了三秒。
    private readonly GatewayHealth _gatewayHealth = new();

    /// <summary>后台探测循环的取消源；退出时取消，别让探测把进程拖住。</summary>
    private readonly CancellationTokenSource _gatewayProbeCts = new();

    private string? LoadTranslationKey() => _secrets.LoadSecret(QwenMtProvider.ApiKeySecretName);

    private TranslationService CreateTranslationService()
    {
        // 未配置自定义地址时交给 provider 使用默认选项，避免只为读取默认地址再创建一份。
        var options = string.IsNullOrWhiteSpace(_settings.OverrideBaseUrl)
            ? null
            : new QwenMtOptions { BaseUrl = _settings.OverrideBaseUrl };
        var ownProvider = new QwenMtProvider(LoadTranslationKey, options);

        // 账号与翻译的超时和代理策略不同，不共享 HttpClient。
        _gatewayHttp = CreateApiHttpClient(TimeSpan.FromSeconds(45), _account!.GatewayBaseUrl);

        // 本地词库缺失（旧安装包、手工删文件）不是错误：只是单英文词回到在线翻译，
        // 所以这里按可选依赖处理，静默降级。索引约 5.8 万条，读取在启动阶段完成，
        // 免得第一次划词时把索引加载时间算进用户等待里。
        var lexicon = EcdictLexicon.TryLoad(Path.Combine(AppContext.BaseDirectory, "dictionary", "ecdict.ftd"));
        if (lexicon is null) Trace("dictionary: ecdict.ftd not found, word lookup falls back to online translation");

        // v72：只共享无状态的网关/自带 Key 选择策略。文档段落必须绕过划词服务的
        // 缓存与“新请求取消旧请求”，否则并发翻译时只剩最后一段。
        _textProvider = new GatewayTranslationProvider(GatewayTranslateAsync, ownProvider);
        return new TranslationService(_textProvider, lexicon, () => _account is { IsSignedIn: true });
    }

    // 回调绑定发起作业的页面。账号切换后旧作业不能通过主窗口找到新账号的文档页。
    private DocumentTranslationCoordinator CreateDocuments(Action<DocumentJobResult> present,
        Action<string> reportError, Action<double, int, int> progress) =>
        new(
            format => format switch
            {
                DocumentFormat.Docx => new DocxDocumentTranslator(),
                _ => new TextDocumentTranslator(format),
            },
            TranslateDocumentSegmentsAsync,
            // 输出目录给 null = 落在源文件旁边，由 coordinator 自己取目录
            outputDirectory: () => null,
            present, reportError, progress, checkpointDirectory: DocumentCheckpointDirectory(), log: Trace);

    private string DocumentCheckpointDirectory()
    {
        // 同一台电脑上同一个文件也可能由不同账号翻译，不能将旧账号的译文合入新作业。
        var scope = $"{_account!.BaseUrl}|{_account.Session?.Profile.Id:N}";
        var account = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(scope));
        return Path.Combine(_settingsService.DirectoryPath, "documents", Convert.ToHexStringLower(account));
    }

    /// <summary>
    /// 文档里的一段。没有 <c>TranslationResult</c> 那条兜底链：段落翻译失败就是失败，
    /// 抛出去让 <see cref="SegmentTranslator"/> 重试、用尽后把这一段标成「未翻译」，
    /// 而不是拿一句空译文写回用户的文档。
    /// </summary>
    private async Task<string> TranslateDocumentSegmentsAsync(
        string text,
        string targetLanguage,
        Guid operationId,
        CancellationToken cancellationToken)
    {
        // 源语言给 auto：文档里的段落可能整段是英文也可能整段是中文，
        // 逐段猜比整份猜更准，而 qwen-mt 接受 auto。
        var request = new TranslationRequest(
            text,
            "auto",
            LanguageCatalog.ToApiName(targetLanguage),
            _settings.Model) { GatewayOperationId = operationId, Workload = TranslationWorkload.Document };
        var result = await _textProvider!.TranslateAsync(request, cancellationToken).ConfigureAwait(false);
        if (result.Succeeded) return result.TranslatedText;

        // 额度/余额耗尽是「换个 Key 或充值」而不是「这一段有问题」：换成专用异常让
        // SegmentTranslator 立刻放弃整份作业，而不是逐段把 3 次重试都打在枯竭的额度上。
        if (result.Error is { Code: TranslationErrorCode.QuotaExhausted } quota)
        {
            throw new QuotaExhaustedException(quota.Message);
        }

        if (result.Error is { Code: TranslationErrorCode.GatewayResultUnavailable } unavailable)
        {
            throw new GatewayResultUnavailableException(unavailable.Message);
        }

        throw new InvalidOperationException(result.Error?.Message ?? "翻译失败");
    }

    /// <summary>
    /// 走开发者网关的那一次翻译。返回 null 表示"这次别用网关"（没登录 / 没有令牌），
    /// 组合 provider 会安静地改用用户自己的 Key，用户不需要知道网关存在。
    /// </summary>
    private Task<TranslationResult?> GatewayTranslateAsync(
        TranslationRequest request,
        CancellationToken cancellationToken) => GuardGatewayAsync("translate", request.GatewayOperationId, async (http, token, headers) =>
        {
            using var provider = new QwenMtProvider(
                () => token,
                new QwenMtOptions
                {
                    BaseUrl = _account!.GatewayBaseUrl,
                    TimeoutSeconds = 45,
                    ExtraHeaders = headers,
                },
                http);
            var gatewayResult = await provider.TranslateAsync(request, cancellationToken);
            NoteGatewayFailure(gatewayResult.Error);
            return gatewayResult;
        }, cancellationToken);

    /// <summary>截图翻译走网关的 /v1/image；返回 null 表示这次别用网关（见文本链路的说明）。</summary>
    private Task<ImageTranslationResult?> GatewayTranslateImageAsync(
        ImageTranslationRequest request,
        CancellationToken cancellationToken) => GuardGatewayAsync("image", null, async (http, token, headers) =>
        {
            using var provider = new QwenMtImageTranslator(
                () => token,
                new QwenMtImageOptions
                {
                    // 图片端点是一整条 URL，网关不拼后缀，所以这里直接给到 /v1/image
                    BaseUrl = _account!.GatewayBaseUrl + "/image",
                    TimeoutSeconds = 60,
                    ExtraHeaders = headers,
                },
                http);
            var imageResult = await provider.TranslateImageAsync(request, cancellationToken);
            NoteGatewayFailure(imageResult.Error);
            return imageResult;
        }, cancellationToken);

    /// <summary>
    /// OCR 走网关时复用同一套令牌与设备头，只是路径换成 /v1/ocr。
    /// 返回 null（没登录 / 拿不到令牌）让 <see cref="GatewayOcrProvider"/> 回落到用户自己的 Key。
    /// </summary>
    private Task<ImageOcrResult?> GatewayRecognizeImageAsync(
        ImageOcrRequest request,
        CancellationToken cancellationToken) => GuardGatewayAsync("ocr", null, async (http, token, headers) =>
        {
            using var client = new QwenOcrClient(
                () => token,
                new QwenOcrOptions
                {
                    BaseUrl = _account!.GatewayBaseUrl + "/ocr",
                    TimeoutSeconds = 60,
                    ExtraHeaders = headers,
                },
                http);
            var ocrResult = await client.RecognizeAsync(request, cancellationToken);
            NoteGatewayFailure(ocrResult.Error);
            return ocrResult;
        }, cancellationToken);

    /// <summary>
    /// 三条网关链路的兜底。任何没预料到的异常都不该让整次翻译 / 截图翻译失败：
    /// 记一行诊断，返回 null，让组合 provider 安静地回落到用户自己的 Key。
    /// 取消要照原样抛上去——那是调用方主动结束，不是网关的错。
    /// </summary>
    private async Task<T?> GuardGatewayAsync<T>(
        string stage,
        Guid? operationId,
        Func<HttpClient, string, IReadOnlyDictionary<string, string>, Task<T>> send,
        CancellationToken cancellationToken) where T : class
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_account is not { IsSignedIn: true } account || !_gatewayHealth.IsUsable) return null;
            var generation = account.SessionGeneration;
            var token = await account.GetAccessTokenAsync(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (!IsCurrentSession(account, generation)) throw new OperationCanceledException(cancellationToken);
            if (string.IsNullOrWhiteSpace(token) || _gatewayHttp is not { } http) return null;

            // 只复用连接，不缓存会轮换的令牌。请求头属于本次操作，内部重试沿用同一 ID。
            var headers = new Dictionary<string, string>
            {
                ["X-FT-Device"] = account.DeviceFingerprint,
                ["X-FT-Request-Id"] = (operationId ?? Guid.NewGuid()).ToString("D"),
            };
            return await send(http, token, headers).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            var message = $"gateway {stage} threw {ex.GetType().Name}: {ex.Message}";
            WindowsSelectionCapture.Diag(message);
            Trace(message);
            return null;
        }
    }

    /// <summary>
    /// 后台探网关有没有人在听，结论写进 <see cref="_gatewayHealth"/>。翻译路径只读结论、从不
    /// 自己发起探测，所以那两秒永远落在后台线程上。网关被标记不可用后每
    /// <see cref="GatewayHealth.DownProbeIntervalMs"/> 重探一次，探通即恢复走网关——
    /// 免费额度链路不能因为一次失败就永久放弃。
    /// </summary>
    private async Task RunGatewayProbeLoopAsync()
    {
        while (!_gatewayProbeCts.IsCancellationRequested)
        {
            if (!_gatewayHealth.IsUsable && _gatewayHealth.TryBeginProbe())
            {
                try { _gatewayHealth.MarkProbed(await ProbeGatewayOnceAsync().ConfigureAwait(false)); }
                finally { _gatewayHealth.EndProbe(); }
            }

            try { await Task.Delay(GatewayHealth.DownProbeIntervalMs, _gatewayProbeCts.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
        }
    }

    /// <summary>连一次网关端口就够判断了：连接被拒和端口无人监听都会在这里失败。</summary>
    private async Task<bool> ProbeGatewayOnceAsync()
    {
        if (!Uri.TryCreate(_account?.GatewayBaseUrl, UriKind.Absolute, out var uri)) return false;
        try
        {
            using var client = new System.Net.Sockets.TcpClient();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await client.ConnectAsync(uri.Host, uri.Port, timeout.Token).ConfigureAwait(false);
            Trace($"gateway probe: {uri.Authority} reachable");
            return true;
        }
        catch (Exception ex)
        {
            Trace($"gateway probe: {uri.Authority} unreachable ({ex.GetType().Name})");
            return false;
        }
    }

    /// <summary>
    /// 5xx 也要歇一会。网关返回 5xx 说明它活着但不肯干活（典型是 Gateway.Enabled=false 时的
    /// <c>503 gateway_disabled</c>），这时每一条翻译都先白跑一次完整往返再回落到自己的 Key，
    /// 用户只感觉到「启动后就慢」。429、额度用完、401 是网关在正常回答，下次照样要问。
    /// </summary>
    private void NoteGatewayFailure(TranslationError? error)
    {
        if (error?.Code is not (TranslationErrorCode.Network or TranslationErrorCode.ServerError)) return;
        _gatewayHealth.MarkDown();
        Trace($"gateway marked down: {error.Message}");
    }
}
