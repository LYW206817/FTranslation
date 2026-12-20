using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;

namespace FastTranslation.Platform.Windows;

/// <summary>
/// 译图浮窗。图片翻译不在原位置覆盖译文（用户决策），译后图单独开一个可拖动的窗口展示：
/// 复制图片 / 另存为 / 关闭。窗口只建一次，换图复用（每次截屏都新建 HWND 会拖慢第二次以后的开窗）。
/// v63：尺寸从「跟着图片缩放」改成固定大小 + 可拖拽边角调整，图在窗内等比缩放，
/// 这样窄长条截图不会再缩成一条缝，用户想放大也能自己拉。
/// </summary>
public sealed partial class ImageResultWindow : IDisposable
{
    private const double DefaultOriginalPanelHeight = 156;
    private const double DefaultBilingualPanelHeight = 96;
    private const double MinTextPanelHeight = 72;
    private const double MinPictureHeight = 80;
    private const double TextResizeStep = 16;

    private const string SaveNoteLabel = "保存到单词本";
    private const string LoadingText = "正在快马加鞭翻译~";

    /// <summary>文字已经上屏、译图还在路上时的占位文案。</summary>
    private const string PictureLoadingText = "正在生成译图~";

    private readonly Window _window;
    private readonly TextBlock _caption = new TextBlock
    {
        FontSize = 13,
        VerticalAlignment = VerticalAlignment.Center,
        TextTrimming = TextTrimming.CharacterEllipsis,
    }.Bind(TextBlock.ForegroundProperty, FtTheme.Keys.TextPrimary);
    private readonly Image _image = new() { Stretch = Stretch.Uniform, Visibility = Visibility.Collapsed };
    private readonly StackPanel _loadingPanel = new()
    {
        VerticalAlignment = VerticalAlignment.Center,
        HorizontalAlignment = HorizontalAlignment.Center,
        Visibility = Visibility.Collapsed,
    };
    private readonly TextBlock _loadingText = new TextBlock
    {
        Text = LoadingText,
        FontSize = 13,
        HorizontalAlignment = HorizontalAlignment.Center,
    }.Bind(TextBlock.ForegroundProperty, FtTheme.Keys.TextSecondary);
    private readonly Ellipse _spinner;
    private readonly RotateTransform _spinnerRotate = new();
    private readonly DockPanel _header;
    private readonly StackPanel _textHost = new() { VerticalAlignment = VerticalAlignment.Top, Visibility = Visibility.Collapsed };
    private readonly DockPanel _recognizedHost;
    // OCR 偶尔认错字符，原文允许修正。已有译文对应识别时的原文，只读但可以选中。
    private readonly TextBox _recognized = ResultTextBox(isReadOnly: false);
    private readonly DockPanel _translatedHost;
    private readonly TextBox _translated = ResultTextBox(isReadOnly: true);
    private readonly ReadAloudButton _readTranslation = new() { Focusable = true };
    private readonly Button _copy = Pill("复制图片", FtTheme.Primary());
    private readonly Button _saveAs = Pill("另存为…", FtTheme.Ghost());
    private readonly Button _saveNote = Pill(SaveNoteLabel, FtTheme.Ghost());
    private readonly RowDefinition _imageRow = new() { Height = new GridLength(1, GridUnitType.Star) };
    private readonly RowDefinition _textRow = new() { Height = GridLength.Auto };
    // 保存反馈留在窗口里，用户不必到通知区找托盘气泡。
    private readonly TextBlock _noteStatus = new()
    {
        FontSize = 12,
        VerticalAlignment = VerticalAlignment.Bottom,
        TextTrimming = TextTrimming.CharacterEllipsis,
    };

    private byte[]? _jpegBytes;
    private ImageNoteContext _noteContext = ImageNoteContext.Empty;
    private string _recognizedOriginal = string.Empty;
    private double? _preferredOriginalHeight;
    private double? _preferredTranslationHeight;
    private bool _hasPictureSpace;

    /// <summary>这一张截图是否已经保存过。文字先到、译图后到时 <see cref="ShowResult"/> 会走两遍，
    /// 已经存过的笔记不能被第二遍刷回「保存到单词本」。</summary>
    private bool _saved;

    /// <summary>创建复用的译图浮窗，等待框选后再显示。</summary>
    public ImageResultWindow() : this(null) { }

    /// <summary>识别文本与译文分别可读，用户编辑识别文本时只更新原文入口。</summary>
    public ImageResultWindow(WindowsReadAloud? readAloud)
    {
        _spinner = CreateSpinner(_spinnerRotate);
        _header = CreateHeader();
        var readOriginal = new ReadAloudButton { Focusable = true };
        readOriginal.Connect(readAloud, "朗读原文");
        _readTranslation.Connect(readAloud, "朗读译文");
        _recognized.TextChanged += (_, _) => readOriginal.SetText(_recognized.Text);
        _recognizedHost = CreateTextPanel("识别到的原文（可修改后保存）", "调整原文高度", _recognized, readOriginal, _noteStatus);
        _translatedHost = CreateTextPanel("译文", "调整译文高度", _translated, _readTranslation);
        _textHost.Children.Add(_recognizedHost);
        _textHost.Children.Add(_translatedHost);

        var root = CreateContent();
        _window = new Window
        {
            WindowStyle = WindowStyle.None,
            AllowsTransparency = true,
            ShowInTaskbar = false,
            Topmost = true,
            // 固定尺寸模式：图片等比缩放在自己的格子里，用户拖边角再改
            SizeToContent = SizeToContent.Manual,
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
            FontFamily = FtTheme.UiFont,
            MinWidth = 520,
            MinHeight = 360,
            Content = root,
        };
        FtTheme.Attach(_window);
        SizeToDefault();
        BindWindowEvents(root);
    }

    /// <summary>点了「保存到单词本」。原文取识别框当前内容，译文是否作数由 <see cref="ImageNoteDraft.Create"/> 判断。</summary>
    public event Action<ImageNoteDraft>? SaveRequested;

    /// <summary>
    /// 等待态：框选结束后立刻开窗，别让用户对着空屏猜程序是不是卡了。
    /// 结果回来时由 <see cref="ShowResult"/> 原地替换内容，窗口尺寸不变。
    /// </summary>
    public void ShowLoading(string caption)
    {
        _caption.Text = caption;
        _image.Source = null;
        _image.Visibility = Visibility.Collapsed;
        _jpegBytes = null;
        StartSpinner(LoadingText);

        // 等待时只留「关闭」：其他按钮都还没有可作用的对象
        SetActionVisibility(Visibility.Collapsed, Visibility.Collapsed);
        // 新的一张截图：保存状态在这里归零，ShowResult 也就不会被二次展示干扰
        _saved = false;
        ResetSaveState();
        _noteContext = ImageNoteContext.Empty;
        ShowText(null);
        _preferredOriginalHeight = null;
        _preferredTranslationHeight = null;
        SetPictureRows(reservePicture: true);

        Present();
    }

    /// <summary>
    /// 图片与 OCR 都没回来时的终态：把转圈换成错误文案，窗口留着让用户看清原因。
    /// v146：原来失败只发托盘气泡，Win11 通知设置会把气泡吞掉，用户看到的就是窗口一直转圈。
    /// </summary>
    public void ShowError(string message)
    {
        _caption.Text = "截图翻译失败";
        StopSpinner();
        _loadingText.Text = message;
        _loadingPanel.Visibility = Visibility.Visible;
        SetActionVisibility(Visibility.Collapsed, Visibility.Collapsed);
        _textHost.Visibility = Visibility.Collapsed;
        Present();
    }

    /// <summary>
    /// 展示一次截图翻译的结果。<paramref name="recognized"/> 为 null 表示 OCR 没成功，
    /// 此时隐藏文本区并禁用「保存到单词本」——存一条只有图没有原文的笔记没有意义。
    /// <paramref name="showActions"/> 为 false 时（图片翻译失败、只有文字）隐藏图片类操作。
    /// <paramref name="note"/> 提供可在原文下方选中和复制的译文，以及保存用的语种与模型。
    /// </summary>
    public void ShowResult(
        byte[]? imageBytes,
        string caption,
        string? recognized,
        bool showActions,
        ImageNoteContext? note = null,
        bool picturePending = false)
    {
        _caption.Text = caption;

        SetActionVisibility(showActions ? Visibility.Visible : Visibility.Collapsed, Visibility.Visible);
        _noteContext = note ?? ImageNoteContext.Empty;
        if (!_saved) ResetSaveState();
        ShowText(recognized);
        ShowPicture(imageBytes, picturePending);
        Present();
    }

    /// <summary>保存成功后锁定按钮，回执由共用提示条展示。</summary>
    public void MarkSaved()
    {
        _saved = true;
        _saveNote.Content = "已保存";
        _saveNote.IsEnabled = false;
        ClearSaveStatus();
    }

    /// <summary>保存失败（未登录、额度用尽、网络）时的窗内提示，可重试所以按钮保持可用。</summary>
    public void ShowSaveError(string message)
    {
        _noteStatus.Text = message;
        _noteStatus.SetResourceReference(TextBlock.ForegroundProperty, FtTheme.Keys.Danger);
        _noteStatus.Visibility = Visibility.Visible;
    }

    /// <summary>收起复用窗口，同时停止仍在运行的等待动画。</summary>
    public void Hide()
    {
        if (!_window.IsVisible) return;
        StopSpinner();
        _window.Hide();
    }

    /// <summary>主题/强调色在设置里改掉后立即重刷。</summary>
    public void RefreshTheme() => FtTheme.Refresh();

    /// <summary>退出应用时关闭窗口并释放其原生句柄。</summary>
    public void Dispose() => _window.Close();

    private void SetActionVisibility(Visibility picture, Visibility note)
    {
        _copy.Visibility = picture;
        _saveAs.Visibility = picture;
        _saveNote.Visibility = note;
    }

    private void ShowPicture(byte[]? imageBytes, bool picturePending)
    {
        var bitmap = imageBytes is { Length: > 0 } ? Decode(imageBytes) : null;
        var hasImage = bitmap is { PixelWidth: > 0, PixelHeight: > 0 };
        _jpegBytes = hasImage ? imageBytes : null;
        _image.Source = hasImage ? bitmap : null;
        _image.Visibility = hasImage ? Visibility.Visible : Visibility.Collapsed;
        if (!hasImage && picturePending) StartSpinner(PictureLoadingText);
        else StopSpinner();

        // 译图回来前先保留图区，避免排好的文本框跳动；译图失败后再把空间交给文字。
        _hasPictureSpace = hasImage || picturePending;
        SetPictureRows(_hasPictureSpace);
        FitTextPanels();
    }

    private void ResetSaveState()
    {
        _saveNote.Content = SaveNoteLabel;
        ClearSaveStatus();
    }

    private void ClearSaveStatus()
    {
        _noteStatus.Text = string.Empty;
        _noteStatus.Visibility = Visibility.Collapsed;
    }

    private void RequestSave()
    {
        var draft = ImageNoteDraft.Create(_recognizedOriginal, _recognized.Text, _noteContext);
        if (draft.SourceText.Length > 0) SaveRequested?.Invoke(draft);
    }

    private void StartSpinner(string text)
    {
        _loadingText.Text = text;
        _loadingPanel.Visibility = Visibility.Visible;
        _spinner.Visibility = Visibility.Visible;
        _spinnerRotate.BeginAnimation(RotateTransform.AngleProperty, new DoubleAnimation
        {
            From = 0,
            To = 360,
            Duration = TimeSpan.FromSeconds(0.8),
            RepeatBehavior = RepeatBehavior.Forever,
        });
    }

    private void StopSpinner()
    {
        // 不停下来会在窗口隐藏后继续跑动画，白白占一个渲染线程
        _spinnerRotate.BeginAnimation(RotateTransform.AngleProperty, null);
        _spinner.Visibility = Visibility.Collapsed;
        _loadingPanel.Visibility = Visibility.Collapsed;
    }

    /// <summary>byte[] → 冻结的 BitmapSource（不用 System.Drawing，本仓没有那个引用）。</summary>
    private static BitmapSource Decode(byte[] bytes)
    {
        using var stream = new MemoryStream(bytes);
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        // OnLoad：流在 EndInit 返回后立刻销毁，所以必须当场把像素读进来
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.StreamSource = stream;
        bitmap.EndInit();
        bitmap.Freeze(); // 冻结后可以跨线程复用，也不会被后续布局改动
        return bitmap;
    }

    private void CopyImage()
    {
        if (_image.Source is not BitmapSource bitmap) return;
        try { Clipboard.SetImage(bitmap); } catch { } // 剪贴板被别的进程锁住时不能把窗口带崩
    }

    private void SaveImage()
    {
        if (_jpegBytes is not { Length: > 0 } bytes) return;
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            FileName = $"翻译结果-{DateTime.Now:yyyyMMdd-HHmmss}.jpg",
            DefaultExt = ".jpg",
            Filter = "JPEG 图片|*.jpg",
        };
        // 指定 owner：浮窗是 Topmost，无主对话框可能被压到它后面
        if (dialog.ShowDialog(_window) != true) return;
        try { File.WriteAllBytes(dialog.FileName, bytes); }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"save image failed: {ex.Message}"); }
    }
}
