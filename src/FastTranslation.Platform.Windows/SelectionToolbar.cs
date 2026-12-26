using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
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
        OverlayWindows.DismissOnEscape(_window, Hide);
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
    /// 拖选贴着选区最后一行下方，双击/三击贴着鼠标位置（选区矩形可能覆盖整句，
    /// 贴矩形会把工具条甩到远离点击处）；没空间时放到上方，再钳制进所在显示器工作区。
    /// 全部按物理像素计算并用 SetWindowPos 落位，避免混合 DPI 下 WPF 的 Left/Top
    /// 按旧窗口 DPI 换算而落错屏幕。悬停会暂停自动隐藏。
    /// </summary>
    public void ShowAt(CapturedSelection captured)
    {
        _selection = captured;
        _save.Visibility = captured.Method == CaptureMethod.LocalSelection ? Visibility.Visible : Visibility.Collapsed;
        // 首次显示前若预热尚未跑完，先建句柄让样式的实际尺寸参与定位；否则 DesiredSize=0 会贴错边。
        _ = new WindowInteropHelper(_window).EnsureHandle();
        // 隐藏的 Window 尚未首帧布局时，直接 Measure(Window) 可能得到 0；测根内容才能拿到真实宽高。
        Size desired;
        if (_window.Content is FrameworkElement content)
        {
            content.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            desired = content.DesiredSize;
        }
        else
        {
            _window.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            desired = _window.DesiredSize;
        }
        var rect = !captured.AnchorAtCursor && captured.Rects.Count > 0 ? captured.Rects[^1] : (ScreenRect?)null;
        var monitorPoint = captured.Anchor == default && rect is { } rectFallback
            ? new ScreenPoint(rectFallback.X + rectFallback.Width / 2, rectFallback.Y + rectFallback.Height / 2)
            : captured.Anchor;
        var monitor = MonitorWorkArea.ForPoint(monitorPoint);
        var work = monitor.WorkPhysical;
        var wPx = (int)Math.Ceiling(desired.Width * monitor.ScaleX);
        var hPx = (int)Math.Ceiling(desired.Height * monitor.ScaleY);

        int leftPx, topPx;
        if (rect is { } r && r.Height > 0 && r.Width > 0)
        {
            leftPx = r.X + r.Width - wPx;
            topPx = r.Y + r.Height + 6;
            if (topPx + hPx > work.Y + work.Height) topPx = r.Y - hPx - 6; // 翻到上方
        }
        else
        {
            leftPx = captured.Anchor.X + 8;
            topPx = captured.Anchor.Y + 14;
            if (topPx + hPx > work.Y + work.Height) topPx = captured.Anchor.Y - hPx - 10;
        }
        leftPx = Math.Clamp(leftPx, work.X, Math.Max(work.X, work.X + work.Width - wPx));
        topPx = Math.Clamp(topPx, work.Y, Math.Max(work.Y, work.Y + work.Height - hPx));

        _window.Left = leftPx / monitor.ScaleX;
        _window.Top = topPx / monitor.ScaleY;
        if (!_window.IsVisible) _window.Show();
        MonitorWorkArea.SetPhysicalPosition(_window, leftPx, topPx);
        _hideTimer.Stop();
        _hideTimer.Start();
    }

    public void Hide()
    {
        _selection = null;
        _hideTimer.Stop();
        if (_window.IsVisible) _window.Hide();
    }

    private bool IsMouseOverPhysical() => ContainsPhysical(WindowsSelectionCapture.CurrentCursorPoint());

    /// <summary>用于点击外部取消的物理像素命中测试。</summary>
    public bool ContainsPhysical(ScreenPoint p)
    {
        if (!_window.IsVisible) return false;
        var hwnd = new WindowInteropHelper(_window).Handle;
        return hwnd != IntPtr.Zero
            && NativeMethods.GetWindowRect(hwnd, out var rect)
            && p.X >= rect.Left && p.X <= rect.Right && p.Y >= rect.Top && p.Y <= rect.Bottom;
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
