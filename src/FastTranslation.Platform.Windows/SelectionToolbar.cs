using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using FastTranslation.Core;

namespace FastTranslation.Platform.Windows;

/// <summary>
/// 划词后显示操作入口，超时、点击外部或新选区时自动隐藏。
/// </summary>
public sealed class SelectionToolbar : IDisposable
{
    private readonly Window _window;
    private readonly DispatcherTimer _hideTimer;
    private readonly Button _save;
    private CapturedSelection? _selection;
    private DpiScale _dpi = new(1.0, 1.0);

    /// <summary>复制工具条当前显示的选区。</summary>
    public event Action<CapturedSelection>? CopyClicked;
    /// <summary>翻译工具条当前显示的选区。</summary>
    public event Action<CapturedSelection>? TranslateClicked;
    /// <summary>启动截图翻译，独立于工具条当前显示的选区。</summary>
    public event Action? ScreenshotClicked;
    /// <summary>启动语音翻译，独立于工具条当前显示的选区。</summary>
    public event Action? SpeechClicked;
    /// <summary>将选中的字幕片段保存到单词本。</summary>
    public event Action<CapturedSelection>? SaveClicked;

    public SelectionToolbar()
    {
        // 同一工具条的五个按钮只需一份样式；图标与文案仍是各自的控件。
        var style = FtTheme.PillGhost();
        var copy = CreateButton(style, "复制", FtTheme.Icons.Copy);
        var translate = CreateButton(style, "翻译", FtTheme.Icons.Bolt, FtTheme.Keys.Brand);
        var screenshot = CreateButton(style, "截图翻译", FtTheme.Icons.Viewfinder);
        var speech = CreateButton(style, "语音翻译", FtTheme.Icons.AudioWave);
        _save = CreateButton(style, "保存到单词本", FtTheme.Icons.Bookmark);
        copy.Click += (_, _) => Raise(CopyClicked);
        translate.Click += (_, _) => Raise(TranslateClicked);
        screenshot.Click += (_, _) => { Hide(); ScreenshotClicked?.Invoke(); };
        speech.Click += (_, _) => { Hide(); SpeechClicked?.Invoke(); };
        _save.Click += (_, _) => Raise(SaveClicked);

        _window = OverlayWindows.Create(CreateContent(copy, translate, screenshot, speech), SizeToContent.WidthAndHeight);
        _window.Focusable = false;
        // 最小化时窗口会报告 96 DPI，首次创建句柄时缓存实际缩放比例。
        _window.SourceInitialized += (_, _) => _dpi = VisualTreeHelper.GetDpi(_window);
        _hideTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(8) };
        _hideTimer.Tick += (_, _) =>
        {
            if (IsMouseOverPhysical()) { _hideTimer.Stop(); _hideTimer.Start(); return; } // 悬停时保活
            _hideTimer.Stop();
            Hide();
        };
    }

    private Border CreateContent(Button copy, Button translate, Button screenshot, Button speech)
    {
        var divider = new Rectangle
        {
            Width = 1,
            Height = 16,
            Margin = new Thickness(2, 0, 2, 0),
            VerticalAlignment = VerticalAlignment.Center,
        }.Bind(Shape.FillProperty, FtTheme.Keys.Hair);

        return new Border
        {
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(4),
            Child = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Children = { copy, divider, translate, screenshot, speech, _save },
            },
        }.Bind(Border.BackgroundProperty, FtTheme.Keys.Surface)
         .Bind(Border.BorderBrushProperty, FtTheme.Keys.Hair);
    }

    private static Button CreateButton(Style style, string label, string icon, string stroke = FtTheme.Keys.TextSecondary)
    {
        var button = new Button
        {
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center,
                Children =
                {
                    FtTheme.Icon(icon, stroke),
                    new TextBlock { Text = label, FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(5, 0, 0, 0) }
                        .Bind(TextBlock.ForegroundProperty, FtTheme.Keys.TextPrimary),
                },
            },
            Style = style,
            Padding = new Thickness(10, 5, 10, 5),
        };
        // 图标与文字组合不会自动暴露按钮名称，显式提供给辅助技术。
        AutomationProperties.SetName(button, label);
        return button;
    }

    private void Raise(Action<CapturedSelection>? handler)
    {
        // 隐藏之前拿到这一份快照：点击时字幕可能已更新，不能重新读取所选文字。
        var selection = _selection;
        Hide();
        if (selection is not null) handler?.Invoke(selection);
    }

    /// <summary>
    /// 贴着选区定位：放在它最后一行的下方，没空间时放到上方(向上拖选
    /// 就不会再遮住文本)；再钳制进显示器工作区；悬停会暂停自动隐藏。
    /// </summary>
    public void ShowAt(CapturedSelection captured)
    {
        _selection = captured;
        _save.Visibility = captured.Method == CaptureMethod.LocalSelection ? Visibility.Visible : Visibility.Collapsed;
        _window.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var wPx = _window.DesiredSize.Width * _dpi.DpiScaleX;
        var hPx = _window.DesiredSize.Height * _dpi.DpiScaleY;

        double leftPx, topPx;
        var rect = captured.Rects.Count > 0 ? captured.Rects[^1] : (ScreenRect?)null;
        if (rect is { } r && r.Height > 0 && r.Width > 0)
        {
            leftPx = Math.Min(r.X + r.Width - wPx, WorkRight() - wPx);
            topPx = r.Y + r.Height + 6;
            if (topPx + hPx > WorkBottom()) topPx = r.Y - hPx - 6; // 翻到上方
        }
        else
        {
            leftPx = captured.Anchor.X + 8;
            topPx = captured.Anchor.Y + 14;
            if (topPx + hPx > WorkBottom()) topPx = captured.Anchor.Y - hPx - 10;
        }
        leftPx = Math.Max(WorkLeft(), Math.Min(leftPx, WorkRight() - wPx));
        topPx = Math.Max(WorkTop(), topPx);

        _window.Left = leftPx / _dpi.DpiScaleX;
        _window.Top = topPx / _dpi.DpiScaleY;
        if (!_window.IsVisible) _window.Show();
        _hideTimer.Stop();
        _hideTimer.Start();
    }

    private static int WorkLeft() => NativeMethods.GetSystemMetrics(76);
    private static int WorkTop() => NativeMethods.GetSystemMetrics(77);
    private static int WorkRight() => WorkLeft() + NativeMethods.GetSystemMetrics(78);
    private static int WorkBottom() => WorkTop() + NativeMethods.GetSystemMetrics(79);

    public void Hide()
    {
        _selection = null;
        _hideTimer.Stop();
        if (_window.IsVisible) _window.Hide();
    }

    private bool IsMouseOverPhysical()
    {
        try
        {
            var p = Mouse.GetPosition(_window);
            return p.X >= 0 && p.Y >= 0 && p.X <= _window.ActualWidth && p.Y <= _window.ActualHeight;
        }
        catch { return false; }
    }

    /// <summary>用于点击外部取消的物理像素命中测试。</summary>
    public bool ContainsPhysical(ScreenPoint p)
    {
        if (!_window.IsVisible) return false;
        var l = _window.Left * _dpi.DpiScaleX;
        var t = _window.Top * _dpi.DpiScaleY;
        var r = l + _window.ActualWidth * _dpi.DpiScaleX;
        var b = t + _window.ActualHeight * _dpi.DpiScaleY;
        return p.X >= l && p.X <= r && p.Y >= t && p.Y <= b;
    }

    /// <summary>主题或强调色变化时刷新共享画刷，不重建控件。</summary>
    public void RefreshTheme() => FtTheme.Refresh();

    /// <summary>现在就创建 HWND(应用样式 + 缓存 DPI)，让第一次真正显示瞬间完成。</summary>
    public void Prewarm() => _ = new WindowInteropHelper(_window).EnsureHandle();

    public void Dispose()
    {
        _hideTimer.Stop();
        _window.Close();
    }
}
