using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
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
    private const double MinimumPlateWidth = 150;
    private const double PlateWidthStep = 24;
    private const double ExtraPlatePadding = 12;
    private Size _otherSize = new(720, 320);
    private SpeechWindowSize? _initialSize;
    private bool _controlsRequested;
    private bool _dragging;
    private SpeechWindowSize? _pendingResize;
    private bool _followQueued;

    internal event Action<bool, SpeechWindowSize>? SizeCommitted;

    internal bool IsMovie => MoviePanel.Visibility == Visibility.Visible;

    private void InitializeLayout()
    {
        AppearanceEditor.Edited += PreviewAppearance;
        AppearanceEditor.CloseRequested += () => AppearancePopup.IsOpen = false;
        SetAppearance(AppSettings.Default());
        MovieSource.IsVisibleChanged += (_, _) => FitContent();
        IsVisibleChanged += (_, _) =>
        {
            // 截图前会临时隐藏整窗，独立的 Popup 不能留在截取区域里。
            if (!IsVisible)
            {
                _controlsRequested = false;
                AppearancePopup.IsOpen = false;
            }
            UpdateControls();
        };
        InitializeControls();
        SizeChanged += (_, _) =>
        {
            FitContent();
            UpdateControls();
        };
        MoviePanel.SizeChanged += (_, _) => UpdateControls();
        MoviePanel.LayoutUpdated += MoviePanel_LayoutUpdated;
        DpiChanged += (_, _) => ScheduleFit();
        SourceInitialized += (_, _) => SystemEvents.DisplaySettingsChanged += DisplaySettingsChanged;
        _pageTimer.Tick += PageTimer_Tick;
        _previewTimer.Tick += PreviewTimer_Tick;
        _readingTimer.Tick += ReadingTimer_Tick;
        Closed += (_, _) =>
        {
            _appearanceLeaveTimer.Stop();
            _appearanceLeaveTimer.Tick -= AppearanceLeaveTimer_Tick;
            MoviePanel.LayoutUpdated -= MoviePanel_LayoutUpdated;
            ResetLiveReading();
            _readingTimer.Tick -= ReadingTimer_Tick;
            ResetLivePreview();
            _previewTimer.Tick -= PreviewTimer_Tick;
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
        var preview = standard || HasLivePreview;
        var sourceSize = compact ? 14 : 16;
        var targetSize = compact ? 17 : 21;
        // 全文可以滚动，保留设定的比例。动态更新字号，不重建已划选的文本框。
        if (!Equals(Resources["HistorySourceSize"], sourceSize * scale))
            Resources["HistorySourceSize"] = sourceSize * scale;
        if (!Equals(Resources["HistoryTargetSize"], targetSize * scale))
            Resources["HistoryTargetSize"] = targetSize * scale;
        // 手动拖到最矮时让三行都可读，不能挤掉预览或让下一行露出半截。
        var room = Math.Max(1, ActualHeight - CaptionInsets);
        if (preview && ActualHeight >= MovieMinHeight)
            scale = Math.Min(scale, (room - 8) / ((2 * sourceSize + targetSize) * 1.4));
        MovieSource.FontSize = MovieNext.FontSize = sourceSize * scale;
        MovieTarget.FontSize = targetSize * scale;
        MovieNext.Visibility = preview ? Visibility.Visible : Visibility.Collapsed;
        if (preview)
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
            }
            if (MovieNext.IsVisible) Follow(MovieNext);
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

    private void InitializeControls()
    {
        MouseEnter += (_, _) => RequestControls(true);
        MouseLeave += (_, _) => RequestControls(false);
        PreviewKeyDown += (_, _) => RequestControls(true);
        Deactivated += (_, _) =>
        {
            _controlsRequested = IsMouseOver;
            UpdateControls();
        };
        AppearancePopup.Child.MouseEnter += (_, _) => _appearanceLeaveTimer.Stop();
        AppearancePopup.Child.MouseLeave += (_, _) => RequestControls(IsMouseOver);
        _appearanceLeaveTimer.Tick += AppearanceLeaveTimer_Tick;
    }

    private void RequestControls(bool requested)
    {
        _appearanceLeaveTimer.Stop();
        if (!requested && AppearancePopup.IsOpen) _appearanceLeaveTimer.Start();
        _controlsRequested = requested;
        UpdateControls();
    }

    private void UpdateControls()
    {
        var empty = IsMovie ? MoviePanel.DataContext is null : _lines.Count == 0;
        // 两种模式共用悬停规则。操作栏隐藏时保留占位，只收窄衬底，字幕不移位。
        var show = empty || !_running && !_paused || _controlsRequested || _dragging || AppearancePopup.IsOpen;
        ControlsBar.Visibility = show ? Visibility.Visible : Visibility.Hidden;
        var top = ControlsBar.ActualHeight + ControlsBar.Margin.Top + ControlsBar.Margin.Bottom;
        var inset = IsMovie ? Math.Max(0, (ActualHeight - top - MoviePanel.ActualHeight) / 2 - 16) : 0;
        Backdrop.Margin = show ? default : new Thickness(0, top + inset, 0, inset);
        UpdatePlateWidth();
    }

    private void MoviePanel_LayoutUpdated(object? sender, EventArgs e)
    {
        // 同样行数下增字不会触发 SizeChanged。只读排版结果，不重新测量文本框或改变折行。
        if (IsVisible && ControlsBar.Visibility == Visibility.Hidden) UpdatePlateWidth();
    }

    private void UpdatePlateWidth()
    {
        var limit = double.PositiveInfinity;
        if (IsMovie && ControlsBar.Visibility == Visibility.Hidden && _lastLook is { IsAutoWidth: true })
        {
            // DesiredSize 已包含两侧边距及下一句预览。按档扩展，避免底板每个字都左右抖动。
            var required = MoviePanel.DesiredSize.Width + ExtraPlatePadding;
            limit = Math.Max(MinimumPlateWidth, Math.Ceiling(required / PlateWidthStep) * PlateWidthStep);
        }
        if (Backdrop.MaxWidth != limit) Backdrop.MaxWidth = limit;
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
            ResetLivePreview();
            ResetLiveReading();
            ResetPages();
            LineScroll.ScrollToEnd();
        }
    }

    private void PlaceAtBottom(WindowInteropHelper interop)
    {
        // v213：首帧之前就按鼠标所在屏幕的物理工作区定位，避免先在默认位置闪一帧。
        var monitor = MonitorWorkArea.ForPoint(WindowsSelectionCapture.CurrentCursorPoint());
        var work = monitor.WorkPhysical;
        if (_initialSize is { } saved)
        {
            // 跨 DPI 的首次移动只改位置。创建句柄前先给定逻辑尺寸，避免沿用默认宽度。
            Width = Math.Min(monitor.Width, Math.Max(MinWidth, saved.Width));
            // 放大字号后重开也要留够高度。同字号下主动拖矮则尊重最后一次手动调节。
            var height = saved.FontScale == FontScale ? saved.Height : HeightForFont(Width, saved.Height, FontScale);
            Height = Math.Min(monitor.Height, Math.Max(MinHeight, height));
        }
        interop.EnsureHandle();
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
        // 上次拖动可能在另一块屏幕，先按这次的工作区夹紧再转整数。
        var width = (int)Math.Min(work.Width, Math.Round(Math.Max(MinWidth, size.Width) * monitor.ScaleX));
        var height = (int)Math.Min(work.Height, Math.Round(Math.Max(MinHeight, size.Height) * monitor.ScaleY));
        var x = Math.Clamp((int)Math.Round(bottomCenter.X - width / 2.0), work.X, work.X + work.Width - width);
        var y = Math.Clamp((int)Math.Round(bottomCenter.Y - height), work.Y, work.Y + work.Height - height);
        // v222：跨屏时同时设置像素尺寸，WPF 会再按新 DPI 缩放一次（720 DIP 变成 411）。
        // 先只移动，让系统维持逻辑尺寸；DpiChanged 后再按新屏幕工作区收边。
        if (MonitorWorkArea.ForWindow(this).ScaleX != monitor.ScaleX)
            MonitorWorkArea.SetPhysicalPosition(this, x, y);
        else
            MonitorWorkArea.SetPhysicalBounds(this, new ScreenRect(x, y, width, height));
    }

    private void Grip_DragStarted(object sender, DragStartedEventArgs e)
    {
        _dragging = true;
        _pendingResize = null;
        UpdateControls();
    }

    private void Grip_DragCompleted(object sender, DragCompletedEventArgs e)
    {
        _dragging = false;
        StateText.Visibility = Visibility.Visible;
        SizeReadout.Visibility = Visibility.Collapsed;
        UpdateControls();
        var resized = _pendingResize;
        _pendingResize = null;
        if (!e.Canceled && resized is not null) SizeCommitted?.Invoke(IsMovie, resized);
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
        _pendingResize = new((int)Math.Round((right - left) / monitor.ScaleX),
            (int)Math.Round((bottom - top) / monitor.ScaleY), IsMovie ? FontScale : 100);
        SizeReadout.Text = $"{_pendingResize.Width} × {_pendingResize.Height}";
        StateText.Visibility = Visibility.Hidden;
        SizeReadout.Visibility = Visibility.Visible;
    }
}
