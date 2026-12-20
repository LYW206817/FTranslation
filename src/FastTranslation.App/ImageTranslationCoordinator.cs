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
/// 截屏翻译的编排：拖框选区域 → 图片翻译（A）与 OCR（B）并行 → 原文再翻一遍文字（C）→ 交给展示层。
/// A、B 各扣一次 ImageQuotaChars（默认 1,000），合起来就是产品口径的「每张截图 2,000 字符起」；
/// C 再按识别出的文字 × 模型倍率另记。结果去向由两个回调决定（成功给载荷，失败只给消息），
/// 所以这里不碰 WPF：App 里分别是 ImageResultWindow 和托盘气泡，测试/换展示方式都不用改这个类。
/// </summary>
internal sealed class ImageTranslationCoordinator : IDisposable
{
    private readonly IImageTranslationProvider _provider;
    private readonly IImageOcrProvider _ocr;
    private readonly TranslationService _translation;
    private readonly Func<AppSettings> _settings;
    private readonly Action<ImageCaptureResult> _present;
    private readonly Action<string> _reportError;
    private readonly Action _waiting;
    private readonly Action _pickFinished;
    private readonly CancellationTokenSource _lifetime = new();

    private int _busy;
    private int _picking;

    public ImageTranslationCoordinator(
        IImageTranslationProvider provider,
        IImageOcrProvider ocr,
        TranslationService translation,
        Func<AppSettings> settings,
        Action<ImageCaptureResult> present,
        Action<string> reportError,
        Action waiting,
        Action pickFinished)
    {
        _provider = provider;
        _ocr = ocr;
        _translation = translation;
        _settings = settings;
        _present = present;
        _reportError = reportError;
        _waiting = waiting;
        _pickFinished = pickFinished;
    }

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
            WindowsSelectionCapture.Diag("image: pick starting");

            CapturedImage? captured;
            Interlocked.Exchange(ref _picking, 1);
            try
            {
                captured = await ScreenRegionPicker.PickAsync(_lifetime.Token);
            }
            finally
            {
                // 先清 picking 再回调：恢复语音浮窗的方法靠这个状态判断「选框是否还盖着屏幕」。
                Interlocked.Exchange(ref _picking, 0);
                // v110: 选框结束（截到或取消）都要通知。App 靠它在截图期间临时收起语音浮窗；
                // 只在成功路径恢复的话，用户按 Esc 取消后浮窗会一直藏着，而语音会话还在计费。
                _pickFinished();
            }

            WindowsSelectionCapture.Diag(captured is null
                ? "image: pick cancelled or produced no region"
                : $"image: picked {captured.Width}x{captured.Height} at {captured.Left},{captured.Top}, {captured.PngBytes.Length}B");
            if (captured is null) return;

            // 框选结束后立刻给个等待态：图片翻译 + OCR + 文字翻译三段串起来要好几秒，
            // 期间原来屏幕上什么都没有，用户会以为程序卡死。
            _waiting();

            var settings = _settings();
            var started = Environment.TickCount64;
            var ocrTask = _ocr.RecognizeAsync(new ImageOcrRequest(captured.PngBytes), _lifetime.Token);
            // v126: 「自动(中英互译)」的目标语言要等 OCR 给出原文才能判（中文截图译成英文、外文译成中文）。
            // 原来目标固定 Chinese，中文截图被要求「中→中」，图片模型原样返回，用户看到截图没变化。
            // 显式目标语言不受影响，仍是译图与 OCR 同时起跑。
            var imageTask = TranslateImageAsync(captured, settings, ocrTask);

            // C（把 OCR 出来的原文再翻一遍文字）只依赖 B，所以 B 一回来就启动，不等 A。
            // 实测同一张图：A≈3.3s、B≈0.9s、C≈0.6s；旧顺序先 WhenAll(A,B) 再跑 C 要 5.2s。
            var textTask = TranslateRecognizedAsync(ocrTask, settings);

            // 谁先回来谁先上屏：文字通常 1.5s 就有，译图要 3s 以上，等齐再显示等于白等。
            var shown = await PresentEarlierAsync(imageTask, textTask, originApp).ConfigureAwait(false);

            var image = await imageTask.ConfigureAwait(false);
            var (ocr, text) = await textTask.ConfigureAwait(false);
            var recognized = ocr.Succeeded ? ocr.Text : string.Empty;
            var translated = text is { Succeeded: true } ? text : null;
            var textError = ocr.Succeeded
                ? (text is { Succeeded: false } failed ? failed.Error?.Message : null)
                : ocr.Error?.Message;

            WindowsSelectionCapture.Diag(
                $"image: done at {Environment.TickCount64 - started}ms; image ok={image.Succeeded} err={image.Error?.Code}/{image.Error?.Message}; ocr ok={ocr.Succeeded} err={ocr.Error?.Code}/{ocr.Error?.Message}; text={text?.Succeeded}");

            if (!image.Succeeded && recognized.Length == 0)
            {
                _reportError(image.Error?.Message ?? ocr.Error?.Message ?? "截图翻译失败");
                return;
            }

            if (_lifetime.IsCancellationRequested) return;

            // 先上屏的那段可能已经把同样的内容给过了（文字先到、译图又失败；或译图先到、OCR 没认出字），
            // 再画一遍只会让窗口闪一下，所以只补真正缺的那一半。
            var needsPicture = image.Succeeded && !shown.Image;
            var needsText = recognized.Length > 0 && !shown.Text;
            // 文字已上屏、译图却失败了：图区的转圈还在转，得再画一次把它收掉，否则窗口一直转下去
            var needsSettle = shown.Text && !image.Succeeded;
            if (!needsPicture && !needsText && !needsSettle) return;

            _present(new ImageCaptureResult(
                image.Succeeded ? image.JpegBytes : null,
                recognized,
                translated?.TranslatedText,
                textError,
                originApp,
                translated?.SourceLanguage ?? string.Empty,
                translated?.TargetLanguage ?? string.Empty,
                translated?.Model ?? string.Empty));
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
            _reportError("截图翻译遇到意外错误，请重试。");
        }
        finally
        {
            Interlocked.Exchange(ref _busy, 0);
        }
    }

    /// <summary>
    /// 两段里先回来的那段先上屏。译图和文字各走各的端点，谁快谁慢每次都不一样，
    /// 等齐再显示就是让用户对着转圈看最慢的那条走完。窗口原地换内容，尺寸不变。
    /// </summary>
    /// <returns>已经上屏的是哪一半，调用方据此决定还要不要补一次。</returns>
    private async Task<(bool Image, bool Text)> PresentEarlierAsync(
        Task<ImageTranslationResult> imageTask,
        Task<(ImageOcrResult Ocr, TranslationResult? Text)> textTask,
        string originApp)
    {
        var first = await Task.WhenAny(imageTask, textTask).ConfigureAwait(false);
        if (first == imageTask)
        {
            if (await imageTask.ConfigureAwait(false) is not { Succeeded: true } image) return (false, false);
            // 原文还没来：先给图，识别框留空、保存按钮等文字回来再启用
            _present(new ImageCaptureResult(image.JpegBytes, string.Empty, null, null, originApp));
            return (true, false);
        }

        var (ocr, text) = await textTask.ConfigureAwait(false);
        if (!ocr.Succeeded || ocr.Text.Length == 0) return (false, false);
        var translated = text is { Succeeded: true } ? text : null;
        // 文字赢下 WhenAny 就说明译图还没回：告诉窗口图区继续转圈占位，
        // 否则图区会先收成 0 行、译图回来再撑开，用户看到版面抖一下。
        _present(new ImageCaptureResult(
            null,
            ocr.Text,
            translated?.TranslatedText,
            translated is null ? text?.Error?.Message : null,
            originApp,
            translated?.SourceLanguage ?? string.Empty,
            translated?.TargetLanguage ?? string.Empty,
            translated?.Model ?? string.Empty,
            PicturePending: true));
        return (false, true);
    }

    /// <summary>
    /// 发起图片翻译。目标为「自动(中英互译)」时先等 OCR：只有原文才能判出该译成英文还是中文，
    /// 判错方向会让图片模型原样返回（中文→中文），看起来就是「截图翻译没反应」。
    /// 显式目标语言不等，保持译图与 OCR 并行。
    /// </summary>
    private async Task<ImageTranslationResult> TranslateImageAsync(
        CapturedImage captured,
        AppSettings settings,
        Task<ImageOcrResult> ocrTask)
    {
        string? sampleText = null;
        if (ImageTranslationPolicy.IsAuto(settings.TargetLanguage))
        {
            var ocr = await ocrTask.ConfigureAwait(false);
            if (ocr.Succeeded) sampleText = ocr.Text;
        }

        var (source, target) = ImageTranslationPolicy.Resolve(settings.SourceLanguage, settings.TargetLanguage, sampleText);
        // Model 留空：设置页里的 Model 是文本模型，图片翻译要用适配器自己的默认模型
        var request = new ImageTranslationRequest(captured.PngBytes, source, target, string.Empty);
        return await _provider.TranslateImageAsync(request, _lifetime.Token).ConfigureAwait(false);
    }

    /// <summary>
    /// OCR 回来就把它翻成文字，不等译图。返回 OCR 结果（失败也要返回，调用方靠它判断有没有原文）
    /// 和文字译文（OCR 没认出字时为 null）。
    /// 语种与模型跟着译文一起交出去：单词本要按它们显示「译自/译成/模型」，漏了就是一条只有中文的孤儿笔记。
    /// </summary>
    private async Task<(ImageOcrResult Ocr, TranslationResult? Text)> TranslateRecognizedAsync(
        Task<ImageOcrResult> ocrTask,
        AppSettings settings)
    {
        var ocr = await ocrTask.ConfigureAwait(false);
        if (!ocr.Succeeded || ocr.Text.Length == 0) return (ocr, null);

        var text = await _translation.TranslateScreenshotAsync(ocr.Text, settings, _lifetime.Token).ConfigureAwait(false);
        return (ocr, text);
    }

    public void Dispose()
    {
        try { _lifetime.Cancel(); } catch { }
        _lifetime.Dispose();
    }
}
