using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using ShapesPath = System.Windows.Shapes.Path;

namespace FastTranslation.Platform.Windows;

public sealed partial class ImageResultWindow
{
    /// <summary>首次打开的目标尺寸。小屏幕上由 <see cref="SizeToDefault"/> 收窄。</summary>
    private const double DefaultWidth = 780;
    private const double DefaultHeight = 620;

    private static readonly Thickness ContentMargin = new(14, 12, 14, 14);
    private static readonly Thickness WindowBorder = new(1);

    private static Ellipse CreateSpinner(RotateTransform rotation) => new Ellipse
    {
        Width = 18,
        Height = 18,
        StrokeThickness = 2,
        // 虚线单位是线宽的倍数：{34,10} 等于「68 虚线 + 20 空隙」，而 18px 圆的周长只有 56，
        // 整圈画满没有空隙，转起来看像素几乎不变（实测四帧只差 4 个像素）。改成三段短弧才看得见转。
        StrokeDashArray = new DoubleCollection { 6, 2.5 },
        HorizontalAlignment = HorizontalAlignment.Center,
        Margin = new Thickness(0, 0, 0, 12),
        RenderTransform = rotation,
        RenderTransformOrigin = new Point(0.5, 0.5),
        Visibility = Visibility.Collapsed,
    }.Bind(Shape.StrokeProperty, FtTheme.Keys.Brand);

    private Grid CreateImageHost()
    {
        _loadingPanel.Children.Add(_spinner);
        _loadingPanel.Children.Add(_loadingText);

        // 转圈和图片同一格：等待时占位、出图时互换，窗口尺寸不变，不会先缩后张。
        return new Grid { Children = { _image, _loadingPanel } };
    }

    private DockPanel CreateHeader()
    {
        _copy.Click += (_, _) => CopyImage();
        _saveAs.Click += (_, _) => SaveImage();
        _saveNote.Click += (_, _) => RequestSave();
        var close = Pill("关闭", FtTheme.PillGhost());
        close.Click += (_, _) => Hide();

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Children = { _copy, _saveAs, _saveNote, close },
        };
        DockPanel.SetDock(actions, Dock.Right);
        return new DockPanel { Margin = new Thickness(0, 0, 0, 10), Children = { actions, _caption } };
    }

    private Border CreateContent()
    {
        var imageHost = CreateImageHost();
        var content = new Grid { Margin = ContentMargin };
        content.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        content.RowDefinitions.Add(_imageRow);
        content.RowDefinitions.Add(_textRow);
        content.Children.Add(_header);
        content.Children.Add(imageHost);
        Grid.SetRow(imageHost, 1);
        content.Children.Add(_textHost);
        Grid.SetRow(_textHost, 2);

        var outer = new Grid();
        outer.Children.Add(content);
        AddResizeGrips(outer);

        return new Border
        {
            BorderThickness = WindowBorder,
            CornerRadius = new CornerRadius(10),
            Child = outer,
        }.Bind(Border.BackgroundProperty, FtTheme.Keys.Surface)
         .Bind(Border.BorderBrushProperty, FtTheme.Keys.Hair);
    }

    private void BindWindowEvents(Border root)
    {
        _window.SizeChanged += (_, _) => FitTextPanels();

        // 无边框窗口没有标题栏可抓：标题条和图片区的空白都用来拖动。
        // 缩放手柄自己会吃掉鼠标事件，这里的兜底判断防止它冒泡上来时变成移动窗口。
        root.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ButtonState != MouseButtonState.Pressed) return;
            if (e.OriginalSource is DependencyObject source && FindAncestor<Thumb>(source) is not null) return;
            _window.DragMove();
        };
        // 浮窗是唯一需要键盘的窗口（另存为对话框 / Esc），所以不像工具栏那样用 WS_EX_NOACTIVATE
        _window.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            e.Handled = true;
            Hide();
        };
    }

    private void Present()
    {
        if (!_window.IsVisible)
        {
            var (x, y) = KeepInsideWorkArea();
            _window.Show();
            // Show 之前窗口没有句柄，且跨屏时 DIP 会按旧 DPI 换算；句柄建好后按物理坐标落位。
            MonitorWorkArea.SetPhysicalPosition(_window, x, y);
        }
        _window.Topmost = true;
        _window.Activate(); // Esc 和另存为对话框都要焦点
    }

    /// <summary>
    /// 窗口被拖到副屏或分辨率变化后，重新开窗时别落到看不见的地方。
    /// v129: 按窗口所在显示器的工作区（物理像素）夹取，返回落位坐标；原来取
    /// SystemParameters.WorkArea 只会把副屏上的窗口拉回主屏。
    /// </summary>
    private (int X, int Y) KeepInsideWorkArea()
    {
        var monitor = CurrentMonitor();
        var work = monitor.WorkPhysical;
        var width = (int)Math.Round(_window.Width * monitor.ScaleX);
        var height = (int)Math.Round(_window.Height * monitor.ScaleY);

        int x, y;
        var hwnd = new WindowInteropHelper(_window).Handle;
        if (hwnd != IntPtr.Zero
            && NativeMethods.GetWindowRect(hwnd, out var rect)
            && rect.Right > rect.Left && rect.Bottom > rect.Top)
        {
            // 用物理矩形恢复上次位置：Left/Top 是 DIP，跨屏或缩放变化后不能直接换算。
            x = rect.Left;
            y = rect.Top;
        }
        else
        {
            // 从未显示过：在光标所在屏居中。
            x = work.X + (work.Width - width) / 2;
            y = work.Y + (work.Height - height) / 2;
        }

        x = Math.Clamp(x, work.X, Math.Max(work.X, work.X + work.Width - width));
        y = Math.Clamp(y, work.Y, Math.Max(work.Y, work.Y + work.Height - height));
        // 先按 DIP 放一次，Show 时不会被创建到屏幕外；Present 之后再用物理坐标纠正。
        _window.Left = x / monitor.ScaleX;
        _window.Top = y / monitor.ScaleY;
        return (x, y);
    }

    private void SizeToDefault()
    {
        var monitor = CurrentMonitor();
        // 固定尺寸在 1366x768 这类屏上会超出工作区，收窄到九折以内
        _window.Width = Math.Min(DefaultWidth, monitor.Width * 0.9);
        _window.Height = Math.Min(DefaultHeight, monitor.Height * 0.9);
    }

    private MonitorWorkArea.Placement CurrentMonitor() =>
        new WindowInteropHelper(_window).Handle != IntPtr.Zero
            ? MonitorWorkArea.ForWindow(_window)
            : MonitorWorkArea.ForPoint(WindowsSelectionCapture.CurrentCursorPoint());

    private void SetPictureRows(bool reservePicture)
    {
        var fill = new GridLength(1, GridUnitType.Star);
        _imageRow.Height = reservePicture ? fill : new GridLength(0);
        _textRow.Height = reservePicture ? GridLength.Auto : fill;
    }

    /// <summary>
    /// 右边、下边、右下角三个缩放手柄。AllowsTransparency 的无边框窗口拿不到系统的
    /// 缩放边框（窗口矩形里全是透明像素，命中测试落不到真边框上），所以自己用 Thumb 实现。
    /// </summary>
    private void AddResizeGrips(Grid outer)
    {
        const double Edge = 6;
        const double Corner = 18;

        var right = Grip(Cursors.SizeWE, HorizontalAlignment.Right, VerticalAlignment.Stretch, Edge, double.NaN);
        right.DragDelta += (_, e) => ResizeBy(e.HorizontalChange, 0);
        var bottom = Grip(Cursors.SizeNS, HorizontalAlignment.Stretch, VerticalAlignment.Bottom, double.NaN, Edge);
        bottom.DragDelta += (_, e) => ResizeBy(0, e.VerticalChange);
        var corner = Grip(Cursors.SizeNWSE, HorizontalAlignment.Right, VerticalAlignment.Bottom, Corner, Corner);
        corner.DragDelta += (_, e) => ResizeBy(e.HorizontalChange, e.VerticalChange);

        // 右下角画两道斜杠，否则用户看不出这里能拉
        var glyph = new ShapesPath
        {
            Data = Geometry.Parse("M 0,10 L 10,0 M 5,15 L 15,5"),
            StrokeThickness = 1,
            StrokeEndLineCap = PenLineCap.Round,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 4, 4),
            IsHitTestVisible = false,
        }.Bind(Shape.StrokeProperty, FtTheme.Keys.TextMuted);

        outer.Children.Add(right);
        outer.Children.Add(bottom);
        outer.Children.Add(corner);
        outer.Children.Add(glyph);
    }

    private static Thumb Grip(Cursor cursor, HorizontalAlignment h, VerticalAlignment v, double width, double height) => new()
    {
        Cursor = cursor,
        HorizontalAlignment = h,
        VerticalAlignment = v,
        Width = width,
        Height = height,
        Background = Brushes.Transparent,
    };

    private void ResizeBy(double dx, double dy)
    {
        _window.Width = Math.Max(_window.MinWidth, _window.Width + dx);
        _window.Height = Math.Max(_window.MinHeight, _window.Height + dy);
    }

    private static T? FindAncestor<T>(DependencyObject? node) where T : DependencyObject
    {
        while (node is not null)
        {
            if (node is T match) return match;
            node = node is Visual ? VisualTreeHelper.GetParent(node) : LogicalTreeHelper.GetParent(node);
        }
        return null;
    }

    private static Button Pill(string text, Style style) => new()
    {
        Content = text,
        Style = style,
        Padding = new Thickness(12, 6, 12, 6),
        Margin = new Thickness(8, 0, 0, 0),
    };
}
