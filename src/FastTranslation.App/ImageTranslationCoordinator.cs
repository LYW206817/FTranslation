using System.Threading;
using FastTranslation.Core;
using FastTranslation.Platform.Windows;

namespace FastTranslation.App;

/// <summary>
/// 一次截图翻译交给展示层的全部东西：译图 + 识别到的原文 + 原文的译文。
/// 三段都可能单独缺席（图片翻译失败、OCR 没认出字、译文没回来），所以全部可空。
/// </summary>
internal sealed record ImageCaptureResult(
    byte[]? JpegBytes,
    string SourceText,
    string? TargetText,
    string? TextError,
    string OriginApp,
    string SourceLanguage = "",
    string TargetLanguage = "",
    string Model = "",
    bool PicturePending = false);

/// <summary>
/// 截图翻译按返回顺序展示译图和文字，不要求两者同时成功。指定方向时译图可与 OCR 并行，
/// 自动方向则要先读原文。三类请求独立记账，窗口和错误提示由外层回调处理。
/// </summary>
internal sealed class ImageTranslationCoordinator(
    IImageTranslationProvider provider,
    IImageOcrProvider ocr,
    TranslationService translation,
    Func<AppSettings> settings,
    Func<bool> isCurrent,
    Action<ImageCaptureResult> present,
    Action<string> reportError,
    Action waiting,
    Action pickFinished) : IDisposable
{
    private readonly CancellationTokenSource _lifetime = new();
    private int _busy;
    private int _picking;

    /// <summary>
    /// 是否有一次截图还没走完（选框、翻译或展示回调）。
    /// App 在收起等待窗之前先查它，免得第二次请求被静默丢弃、界面看起来像没反应。
    /// </summary>
    public bool IsBusy => Volatile.Read(ref _busy) != 0;

    /// <summary>
    /// 是否正处在选框阶段（全屏遮罩已经亮起来）。App 用它挡掉会亮出新窗口的入口：
    /// 这期间任何可见窗口都可能落进随后 BitBlt 截取的那块画面。与 <see cref="IsBusy"/> 不同，
    /// 选框结束后的翻译处理阶段不算 picking。
    /// </summary>
    public bool IsPicking => Volatile.Read(ref _picking) != 0;

    /// <summary>
    /// 一次完整流程：拖框 → 翻译 → 展示。用户取消（Esc/右键/框太小）静默返回。
    /// 上一次没结束时直接忽略新请求：两个拖框 overlay 会互相把对方的灰罩截进图片里。
    /// </summary>
    public async Task RunAsync()
    {
        if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0)
        {
            WindowsSelectionCapture.Diag("image: ignored, previous run still busy");
            return;
        }
        try
        {
            // origin_app 必须在拖框之前读：拖框 overlay 起来后前台就变成了本程序。
            var originApp = ForegroundInfo.ProcessName();
            var captured = await PickAsync();
            WindowsSelectionCapture.Diag(captured is null
                ? "image: pick cancelled or produced no region"
                : $"image: picked {captured.Width}x{captured.Height} at {captured.Left},{captured.Top}, {captured.PngBytes.Length}B");
            if (captured is null || !isCurrent()) return;

            // 框选完成后立刻给出等待态，不能让用户在首个网络请求返回前看着空屏。
            waiting();
            await TranslateAndPresentAsync(captured.PngBytes, originApp, _lifetime.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // 退出时取消：没有窗口可展示，也不需要报错
        }
        catch (Exception ex)
        {
            // 异常原来只走托盘气泡，气泡不弹时用户和排查者都看不到任何线索。
            // 已知的网络/上游错误在上面的分支里已有业务文案；走到这里的是意外异常，
            // 英文异常只进诊断日志，界面上给一句可行动的中文。
            WindowsSelectionCapture.Diag($"image: failed {ex.GetType().Name}: {ex.Message}");
            if (isCurrent()) reportError("截图翻译遇到意外错误，请重试。");
        }
        finally
        {
            Interlocked.Exchange(ref _busy, 0);
        }
    }

    private async Task<CapturedImage?> PickAsync()
    {
        WindowsSelectionCapture.Diag("image: pick starting");
        Interlocked.Exchange(ref _picking, 1);
        try
        {
            return await ScreenRegionPicker.PickAsync(_lifetime.Token);
        }
        finally
        {
            // v110：Esc 也要在原 UI 线程恢复语音窗。回调会检查选框是否已经退出，必须先清状态。
            Interlocked.Exchange(ref _picking, 0);
            pickFinished();
        }
    }

    private async Task TranslateAndPresentAsync(byte[] pngBytes, string originApp, CancellationToken token)
    {
        var snapshot = settings();
        var started = Environment.TickCount64;
        var recognition = ocr.RecognizeAsync(new ImageOcrRequest(pngBytes), token);
        // 自动方向等 OCR，指定方向与 OCR 并行；文字翻译不必等译图完成。
        var imageTask = TranslateImageAsync(pngBytes, snapshot, recognition, token);
        var textTask = TranslateRecognizedAsync(recognition, snapshot, token);
        var imageFirst = await Task.WhenAny(imageTask, textTask).ConfigureAwait(false) == imageTask;

        if (imageFirst)
        {
            if (await imageTask.ConfigureAwait(false) is { Succeeded: true } preview)
                present(new ImageCaptureResult(preview.JpegBytes, string.Empty, null, null, originApp));
        }
        else
        {
            var (source, target) = await textTask.ConfigureAwait(false);
            if (source.Succeeded)
                present(ComposeResult(originApp, source, target, null, picturePending: true));
        }

        var image = await imageTask.ConfigureAwait(false);
        var (recognized, translated) = await textTask.ConfigureAwait(false);
        WindowsSelectionCapture.Diag(
            $"image: done at {Environment.TickCount64 - started}ms; image ok={image.Succeeded} err={image.Error?.Code}/{image.Error?.Message}; ocr ok={recognized.Succeeded} err={recognized.Error?.Code}/{recognized.Error?.Message}; text={translated?.Succeeded}");

        if (!image.Succeeded && !recognized.Succeeded)
        {
            reportError(image.Error?.Message ?? recognized.Error?.Message ?? "截图翻译失败");
            return;
        }

        // 只在「已有图且没有文字」时跳过重绘；文字先到即使译图失败也必须收起占位转圈。
        if (_lifetime.IsCancellationRequested || (imageFirst && !recognized.Succeeded)) return;
        present(ComposeResult(originApp, recognized, translated, image.Succeeded ? image.JpegBytes : null));
    }

    private static ImageCaptureResult ComposeResult(string originApp, ImageOcrResult source,
        TranslationResult? target, byte[]? jpeg, bool picturePending = false)
    {
        // 首次上屏与补图使用同一组元数据，保存时不会因为到达顺序而丢失语种或模型。
        var translated = target is { Succeeded: true } ? target : null;
        return new ImageCaptureResult(
            jpeg,
            source.Succeeded ? source.Text : string.Empty,
            translated?.TranslatedText,
            source.Error?.Message ?? target?.Error?.Message,
            originApp,
            translated?.SourceLanguage ?? string.Empty,
            translated?.TargetLanguage ?? string.Empty,
            translated?.Model ?? string.Empty,
            picturePending);
    }

    // v126：自动目标必须根据识别结果决定方向，否则中文截图可能被要求译成中文。
    private async Task<ImageTranslationResult> TranslateImageAsync(
        byte[] pngBytes,
        AppSettings settings,
        Task<ImageOcrResult> ocrTask, CancellationToken token)
    {
        string? sampleText = null;
        if (ImageTranslationPolicy.IsAuto(settings.TargetLanguage))
        {
            var recognized = await ocrTask.ConfigureAwait(false);
            if (recognized.Succeeded) sampleText = recognized.Text;
        }

        var (source, target) = ImageTranslationPolicy.Resolve(settings.SourceLanguage, settings.TargetLanguage, sampleText);
        // Model 留空：设置页里的 Model 是文本模型，图片翻译要用适配器自己的默认模型
        var request = new ImageTranslationRequest(pngBytes, source, target, string.Empty);
        EnsureCurrent(token);
        return await provider.TranslateImageAsync(request, token).ConfigureAwait(false);
    }

    /// <summary>
    /// OCR 回来就把它翻成文字，不等译图。返回 OCR 结果（失败也要返回，调用方靠它判断有没有原文）
    /// 和文字译文（OCR 没认出字时为 null）。
    /// 语种与模型跟着译文一起交出去：单词本要按它们显示「译自/译成/模型」，漏了就是一条只有中文的孤儿笔记。
    /// </summary>
    private async Task<(ImageOcrResult Ocr, TranslationResult? Text)> TranslateRecognizedAsync(
        Task<ImageOcrResult> ocrTask,
        AppSettings settings, CancellationToken token)
    {
        var recognized = await ocrTask.ConfigureAwait(false);
        if (!recognized.Succeeded) return (recognized, null);

        EnsureCurrent(token);
        var text = await translation.TranslateScreenshotAsync(recognized.Text, settings, token).ConfigureAwait(false);
        return (recognized, text);
    }

    // OCR 供应方可能忽略取消信号。旧图片和文字都不能继续使用下一个账号的凭据。
    private void EnsureCurrent(CancellationToken token)
    {
        if (!isCurrent()) throw new OperationCanceledException(token);
        token.ThrowIfCancellationRequested();
    }

    public void Dispose()
    {
        try
        {
            _lifetime.Cancel();
        }
        catch (Exception ex) when (ex is ObjectDisposedException or AggregateException)
        {
            // 退出时允许重复释放；某个取消回调失败也不能阻止其余窗口退出。
            WindowsSelectionCapture.Diag($"image: cancellation failed {ex.GetType().Name}");
        }
        finally
        {
            _lifetime.Dispose();
        }
    }
}
