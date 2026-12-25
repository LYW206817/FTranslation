using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using FastTranslation.Core;
using FastTranslation.Platform.Windows;
using Microsoft.Win32;
using SpeechMode = FastTranslation.Core.Speech.SpeechMode;

namespace FastTranslation.App.Speech;

public sealed partial class SpeechWindow
{
    private const double BottomInset = 80;
    private const double MovieMinHeight = 136;
    private const double HistoryMinHeight = 200;
    private const double CaptionInsets = 50;
    private const double CompactWidth = 440;
    private const double CompactPairHeight = 43;
    private const double PairHeight = 52;
    private Size _otherSize = new(720, 320);
    private bool _keyboardNavigation;
    private bool _followQueued;

    private bool IsMovie => MoviePanel.Visibility == Visibility.Visible;

    private void InitializeLayout()
    {
        AppearanceEditor.Edited += PreviewAppearance;
        AppearanceEditor.CloseRequested += () => AppearancePopup.IsOpen = false;
        SetAppearance(AppSettings.Default());
        MovieSource.IsVisibleChanged += (_, _) => FitContent();
        IsVisibleChanged += (_, _) =>
        {
            // 截图前会临时隐藏整窗，独立的 Popup 不能留在截取区域里。
            if (!IsVisible) AppearancePopup.IsOpen = false;
        };
        MouseEnter += (_, _) => UpdateControls();
        MouseLeave += (_, _) => UpdateControls();
        PreviewMouseDown += (_, _) => _keyboardNavigation = false;
        PreviewKeyDown += (_, _) =>
        {
            _keyboardNavigation = true;
            UpdateControls();
        };
        Deactivated += (_, _) =>
        {
            _keyboardNavigation = false;
            UpdateControls();
        };
        SizeChanged += (_, _) => FitContent();
        MoviePanel.SizeChanged += (_, _) => UpdateControls();
        DpiChanged += (_, _) => ScheduleFit();
        SourceInitialized += (_, _) => SystemEvents.DisplaySettingsChanged += DisplaySettingsChanged;
        _pageTimer.Tick += PageTimer_Tick;
        _holdTimer.Tick += HoldTimer_Tick;
        _readingTimer.Tick += ReadingTimer_Tick;
        Closed += (_, _) =>
        {
            ResetLiveReading();
            _readingTimer.Tick -= ReadingTimer_Tick;
            ResetCaptionHold();
            _holdTimer.Tick -= HoldTimer_Tick;
            ResetPages();
            _pageTimer.Tick -= PageTimer_Tick;
            SystemEvents.DisplaySettingsChanged -= DisplaySettingsChanged;
            _timer.Stop();
        };
    }

    private void FitContent()
    {
        // 最窄时优先保住拖动区和全部会话操作，完整状态仍可在拖动区悬停查看。
        UsageText.Visibility = ActualWidth < 596 ? Visibility.Collapsed : Visibility.Visible;
        ElapsedText.Visibility = ActualWidth < 461 ? Visibility.Collapsed : Visibility.Visible;
        var compact = ActualHeight < 152 || ActualWidth < CompactWidth;
        var scale = FontScale / 100d;
        var standard = Mode == SpeechMode.Standard;
        var sourceSize = compact ? 14 : 16;
        var targetSize = compact ? 17 : 21;
        // 全文可以滚动，保留设定的比例。动态更新字号，不重建已划选的文本框。
        if (!Equals(Resources["HistorySourceSize"], sourceSize * scale))
            Resources["HistorySourceSize"] = sourceSize * scale;
        if (!Equals(Resources["HistoryTargetSize"], targetSize * scale))
            Resources["HistoryTargetSize"] = targetSize * scale;
        // 手动拖到最矮时让三行都可读，不能挤掉预览或让下一行露出半截。
        var room = Math.Max(1, ActualHeight - CaptionInsets);
        if (standard && ActualHeight >= MovieMinHeight)
            scale = Math.Min(scale, (room - 8) / ((2 * sourceSize + targetSize) * 1.4));
        MovieSource.FontSize = MovieNext.FontSize = sourceSize * scale;
        MovieTarget.FontSize = targetSize * scale;
        MovieNext.Visibility = standard ? Visibility.Visible : Visibility.Collapsed;
        if (standard)
        {
            var sourceHeight = Math.Ceiling(MovieSource.FontSize * 1.4);
            var targetHeight = Math.Ceiling(MovieTarget.FontSize * 1.4);
            var lines = Math.Max(1, (int)((room - sourceHeight - 6) / (sourceHeight + targetHeight)));
            MovieSource.MaxLines = MovieTarget.MaxLines = lines;
            MovieSourceSlot.Height = lines * sourceHeight;
            MovieTargetSlot.Height = lines * targetHeight;
        }
        else
        {
            MovieSourceSlot.Height = MovieTargetSlot.Height = double.NaN;
            var available = room / scale;
            MovieSource.MaxLines = Math.Max(1, (int)(available / (compact ? CompactPairHeight : PairHeight)));
            MovieTarget.MaxLines = MovieSource.Visibility == Visibility.Visible
                ? MovieSource.MaxLines
                : Math.Max(1, (int)(available / (compact ? 24 : 29)));
        }
        FollowLiveCaption();
    }

    private void FollowLiveCaption()
    {
        if (!IsMovie || _followQueued || MoviePanel.DataContext is not SpeechLineRow) return;
        // v225：无分段提示或窄窗长句也可能一直没有终稿。等绑定更新后合并本帧的定位，不移动选区。
        _followQueued = true;
        // v263：标准字幕必须等排版完成，首帧在 Render 优先级读取 LineCount 可能仍是 -1。
        var priority = Mode == SpeechMode.Standard ? DispatcherPriority.Loaded : DispatcherPriority.Render;
        Dispatcher.BeginInvoke(priority, () =>
        {
            _followQueued = false;
            if (!IsVisible || !IsMovie || SelectedCaption() is not null) return;
            // v266：等本帧绑定、排版完成才承认已显示；写入历史列表不等于电影字幕已上屏。
            if (Mode == SpeechMode.Standard)
            {
                RememberPresentation(MoviePanel.DataContext as SpeechLineRow);
                Follow(MovieNext);
            }
            if (FollowStandardPages()) return;
            Follow(MovieSource);
            Follow(MovieTarget);
        });

        static void Follow(TextBox box)
        {
            if (!box.IsVisible) return;
            // 划选结束后即使键盘焦点已离开，WPF 也可能把旧插入点滚回首行，抵消 ScrollToEnd。
            if (box.SelectionLength == 0) box.CaretIndex = box.Text.Length;
            box.ScrollToEnd();
        }
    }

    private void UpdateControls()
    {
        var empty = IsMovie ? MoviePanel.DataContext is null : _lines.Count == 0;
        var show = empty || !_running || IsMouseOver || _keyboardNavigation || AppearancePopup.IsOpen;
        ControlsBar.Visibility = show ? Visibility.Visible : Visibility.Hidden;
        // 隐藏操作栏后只衬文字所在的区域，同语种收成一行时衬底也一起收窄。
        var top = ControlsBar.ActualHeight + ControlsBar.Margin.Top + ControlsBar.Margin.Bottom;
        var inset = IsMovie ? Math.Max(0, (ActualHeight - top - MoviePanel.ActualHeight) / 2 - 16) : 0;
        Backdrop.Margin = show ? default : new Thickness(0, top + inset, 0, inset);
    }

    private void Mode_Click(object sender, RoutedEventArgs e) => ToggleMode();

    internal void ToggleMode()
    {
        var movie = !IsMovie;
        var monitor = MonitorWorkArea.ForWindow(this);
        var anchor = PointToScreen(new Point(ActualWidth / 2, ActualHeight));
        var size = _otherSize;
        _otherSize = new Size(ActualWidth, ActualHeight);
        MinHeight = movie ? MovieMinHeight : HistoryMinHeight;
        MoviePanel.Visibility = movie ? Visibility.Visible : Visibility.Collapsed;
        LineScroll.Visibility = movie ? Visibility.Collapsed : Visibility.Visible;
        ModeButton.Content = movie ? "全文" : "字幕";
        // 以底边中点为锚切换，避免切到更高的全文视图后操作区落到任务栏外。
        Place(monitor, anchor, size);
        RefreshView();
        if (!movie)
        {
            ResetLiveReading();
            ResetPages();
            LineScroll.ScrollToEnd();
        }
    }

    private void PlaceAtBottom()
    {
        // v213：首帧之前就按鼠标所在屏幕的物理工作区定位，避免先在默认位置闪一帧。
        var monitor = MonitorWorkArea.ForPoint(WindowsSelectionCapture.CurrentCursorPoint());
        var work = monitor.WorkPhysical;
        Place(monitor, new Point(work.X + work.Width / 2.0, work.Y + work.Height - BottomInset * monitor.ScaleY),
            new Size(Width, Height));
    }

    private void DisplaySettingsChanged(object? sender, EventArgs e) => ScheduleFit();

    private void ScheduleFit()
    {
        // 系统事件可能来自非 UI 线程，且跨屏换 DPI 时 WPF 会先应用系统建议的位置。
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (IsVisible) Place(MonitorWorkArea.ForWindow(this),
                PointToScreen(new Point(ActualWidth / 2, ActualHeight)), new Size(ActualWidth, ActualHeight));
        });
    }

    private void Place(MonitorWorkArea.Placement monitor, Point bottomCenter, Size size)
    {
        var work = monitor.WorkPhysical;
        var width = Math.Min(work.Width, (int)Math.Round(size.Width * monitor.ScaleX));
        var height = Math.Min(work.Height, (int)Math.Round(size.Height * monitor.ScaleY));
        var x = Math.Clamp((int)Math.Round(bottomCenter.X - width / 2.0), work.X, work.X + work.Width - width);
        var y = Math.Clamp((int)Math.Round(bottomCenter.Y - height), work.Y, work.Y + work.Height - height);
        // v222：跨屏时同时设置像素尺寸，WPF 会再按新 DPI 缩放一次（720 DIP 变成 411）。
        // 先只移动，让系统维持逻辑尺寸；DpiChanged 后再按新屏幕工作区收边。
        if (MonitorWorkArea.ForWindow(this).ScaleX != monitor.ScaleX)
            MonitorWorkArea.SetPhysicalPosition(this, x, y);
        else
            MonitorWorkArea.SetPhysicalBounds(this, new ScreenRect(x, y, width, height));
    }

    private void Grip_DragDelta(object sender, DragDeltaEventArgs e)
    {
        if (sender is not Thumb grip) return;
        var monitor = MonitorWorkArea.ForWindow(this);
        var dx = (int)Math.Round(e.HorizontalChange * monitor.ScaleX);
        var dy = (int)Math.Round(e.VerticalChange * monitor.ScaleY);
        if (grip == MoveGrip)
        {
            var anchor = PointToScreen(new Point(ActualWidth / 2, ActualHeight));
            Place(MonitorWorkArea.ForPoint(WindowsSelectionCapture.CurrentCursorPoint()),
                new Point(anchor.X + dx, anchor.Y + dy), new Size(ActualWidth, ActualHeight));
            return;
        }

        // Thumb 给出相对当前边的 DIP 位移。先转物理像素，只夹住正在拖的边，对边必须保持原位。
        var work = monitor.WorkPhysical;
        var origin = PointToScreen(new Point());
        var left = (int)Math.Round(origin.X);
        var top = (int)Math.Round(origin.Y);
        var right = left + (int)Math.Round(ActualWidth * monitor.ScaleX);
        var bottom = top + (int)Math.Round(ActualHeight * monitor.ScaleY);
        var minWidth = (int)Math.Ceiling(MinWidth * monitor.ScaleX);
        var minHeight = (int)Math.Ceiling(MinHeight * monitor.ScaleY);
        if (grip.HorizontalAlignment == HorizontalAlignment.Left)
            left = Math.Clamp(left + dx, work.X, Math.Max(work.X, right - minWidth));
        if (grip.HorizontalAlignment == HorizontalAlignment.Right)
            right = Math.Clamp(right + dx, Math.Min(left + minWidth, work.X + work.Width), work.X + work.Width);
        if (grip.VerticalAlignment == VerticalAlignment.Top)
            top = Math.Clamp(top + dy, work.Y, Math.Max(work.Y, bottom - minHeight));
        if (grip.VerticalAlignment == VerticalAlignment.Bottom)
            bottom = Math.Clamp(bottom + dy, Math.Min(top + minHeight, work.Y + work.Height), work.Y + work.Height);
        MonitorWorkArea.SetPhysicalBounds(this, new ScreenRect(left, top, right - left, bottom - top));
    }
}
