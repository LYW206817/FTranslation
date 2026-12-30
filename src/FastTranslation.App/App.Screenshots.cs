using FastTranslation.Core;
using FastTranslation.Platform.Windows;
using FastTranslation.Providers.QwenMt;

namespace FastTranslation.App;

public partial class App
{
    private HotkeyService? _imageHotkey;
    private ImageResultWindow? _imageWindow;
    private ImageTranslationCoordinator? _imageCoordinator;
    private IImageTranslationProvider? _imageProvider;
    private IImageOcrProvider? _ocrProvider;

    private void InitializeScreenshots()
    {
        // 译图和 OCR 并发执行，各自独立重试与计费；只有识别后的文字回到文本翻译链路。
        _imageProvider = new GatewayImageTranslationProvider(
            GatewayTranslateImageAsync, new QwenMtImageTranslator(LoadTranslationKey));
        _ocrProvider = new GatewayOcrProvider(GatewayRecognizeImageAsync, new QwenOcrClient(LoadTranslationKey));
    }

    private void CancelScreenshot()
    {
        var old = _imageCoordinator;
        _imageCoordinator = null;
        _speechHiddenForCapture = false;
        old?.Dispose();
        if (_imageWindow is not { } window) return;
        _imageWindow = null;
        window.SaveRequested -= SaveScreenshotText;
        window.Hide();
        window.Dispose();
    }

    private ImageResultWindow EnsureImageWindow()
    {
        if (_imageWindow is not null) return _imageWindow;
        _imageWindow = new ImageResultWindow(ReadAloud);
        _imageWindow.SaveRequested += SaveScreenshotText;
        return _imageWindow;
    }

    private ImageTranslationCoordinator CreateScreenshot(AccountCoordinator account)
    {
        var window = EnsureImageWindow();
        var generation = account.SessionGeneration;
        ImageTranslationCoordinator? run = null;
        bool IsCurrent() => !_reallyExiting && IsCurrentSession(account, generation)
            && ReferenceEquals(run, _imageCoordinator);

        // 后台拿到结果和 Dispatcher 真正执行之间也可能换号或开始了下一张截图。
        void Dispatch(Action action) => OnUiThread(() =>
        {
            if (IsCurrent()) action();
        });

        run = new ImageTranslationCoordinator(
            _imageProvider!, _ocrProvider!, _translation!, () => _settings, IsCurrent,
            result => Dispatch(() => ShowScreenshotResult(result)),
            message => Dispatch(() => ShowScreenshotError(message)),
            () => Dispatch(() => window.ShowLoading("截图翻译 · 正在翻译")),
            () => Dispatch(RestoreSpeechWindowAfterCapture));
        return run;
    }

    /// <summary>三个入口（工具栏按钮 / 托盘菜单 / Ctrl+Alt+S）都只调这一个方法。</summary>
    private void RunScreenshotTranslation()
    {
        if (!_startupResolved) return;
        // v184：截图翻译（含 OCR）与文本翻译同一前置条件——必须登录。原来这里查的是
        // 本机有没有自带 Key，而 v45 起图片已经能走网关，登录用户不配 Key 也被拦，
        // 与账号模型矛盾；改成登录判定后，未登录连取图都不开始。
        if (_account is not { IsSignedIn: true } account)
        {
            _tray?.ShowBalloon("截图翻译", "先登录账号再翻译");
            ToastWindow.Show("未登录：先登录后再翻译。", "去登录", ShowAuthWindow);
            return;
        }

        WindowsSelectionCapture.Diag(
            $"screenshot: requested, coordinator={(_imageCoordinator is not null ? "set" : "NULL")}");

        if (_imageCoordinator is { IsBusy: true })
        {
            // v110: 以前先把等待窗收起来，再进协调器才发现忙——用户看到的是「窗没了、
            // 选框也没起来」，以为热键失灵。忙时在收起任何窗口之前就明确提示。
            ToastWindow.Show("上一张截图还在翻译，请稍候。");
            return;
        }

        HideSelectionWindows();
        _imageWindow?.Hide(); // 浮窗是 Topmost，不先收起会被截进下一张图
        HideSpeechWindowForCapture(); // 语音浮窗同样置顶，落在选区里会被 BitBlt 一起截进去
        _imageCoordinator?.Dispose();
        _imageCoordinator = CreateScreenshot(account);
        _ = _imageCoordinator.RunAsync();
    }

    private void ShowScreenshotResult(ImageCaptureResult result)
    {
        // 登出后迟到的回包不能再把结果窗盖到登录窗上。
        if (_account is not { IsSignedIn: true }) return;
        _imageWindow?.ShowResult(
            result.JpegBytes,
            CaptureCaption(result),
            result.SourceText.Length > 0 ? result.SourceText : null,
            showActions: result.JpegBytes is not null,
            new ImageNoteContext(
                result.TargetText ?? string.Empty,
                result.SourceLanguage,
                result.TargetLanguage,
                result.Model),
            result.PicturePending);
    }

    private void ShowScreenshotError(string message)
    {
        // v146：等待窗已经开着了，失败必须在这里收掉转圈；只发气泡时
        // Win11 的通知设置会把气泡吞掉，用户看到的就是「一直正在翻译」。
        // 网络类错误先给一句中文结论，原始 SSL/HTTP 细节留在第二行便于排查。
        var text = message.StartsWith("网络错误:", StringComparison.Ordinal)
            ? "网络连接失败，请检查代理或网络后重试。" + Environment.NewLine + message
            : message;
        _imageWindow?.ShowError(text);
    }

    /// <summary>译图窗标题栏：来源进程 + 文本链路的异常（有才拼）。</summary>
    private static string CaptureCaption(ImageCaptureResult result)
    {
        var caption = string.IsNullOrWhiteSpace(result.OriginApp)
            ? "截图翻译"
            : "截图翻译 · 来自 " + result.OriginApp;
        if (!string.IsNullOrWhiteSpace(result.TextError)) caption += " · " + result.TextError;
        return caption;
    }
}
