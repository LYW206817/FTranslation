using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using FastTranslation.Core;
using FastTranslation.Core.Notes;
using FastTranslation.Platform.Windows;

namespace FastTranslation.App;

/// <summary>
/// 非模态提示条：默认显示在主屏右下角，也可在原结果卡位置反馈保存成功。
/// 用于「注册成功 / 登录成功 / 还没登录」这类不值得打断用户、又必须有回应的反馈。
/// </summary>
public sealed partial class ToastWindow : Window
{
    private const int AutoHideMs = 3_000;

    /// <summary>带按钮时要多留一会，否则来不及点就走。</summary>
    private const int WithActionHoldMs = 6_000;
    private const double ScreenInset = 12;
    private static readonly TimeSpan MinimumRemaining = TimeSpan.FromMilliseconds(250);

    private static ToastWindow? Current;
    private readonly DispatcherTimer _timer;
    private readonly Action? _onAction;
    private TimeSpan _remaining;
    private long _resumedAt;

    private ToastWindow(string message, string? actionLabel, Action? onAction, bool isSuccess)
    {
        InitializeComponent();
        MessageText.Text = message;
        if (isSuccess)
        {
            // 只有已完成的操作才使用随强调色变化的成功配色，便于和待操作的提示区分。
            ToastCard.SetResourceReference(Border.BackgroundProperty, "ToastSuccessFillBrush");
            ToastCard.SetResourceReference(Border.BorderBrushProperty, "ToastSuccessBorderBrush");
            StatusBadge.SetResourceReference(Border.BackgroundProperty, "SurfaceBrush");
            InfoGlyph.Visibility = Visibility.Collapsed;
            SuccessGlyph.Visibility = Visibility.Visible;
        }
        var hasAction = !string.IsNullOrEmpty(actionLabel);
        if (hasAction)
        {
            ActionButton.Content = actionLabel;
            ActionButton.Visibility = Visibility.Visible;
            _onAction = onAction;
        }
        _remaining = TimeSpan.FromMilliseconds(hasAction ? WithActionHoldMs : AutoHideMs);
        _timer = new DispatcherTimer();
        _timer.Tick += (_, _) => Close();
    }

    /// <summary>弹出一条提示；上一条还没消失会被替换掉，同一时刻只留一条。</summary>
    /// <param name="message">正文，超出可用宽度时换行。</param>
    /// <param name="actionLabel">动作按钮文字；为空表示纯提示。</param>
    /// <param name="onAction">点按钮时执行；给了 <paramref name="actionLabel"/> 就应该给。</param>
    public static void Show(string message, string? actionLabel = null, Action? onAction = null) =>
        ShowCore(message, actionLabel, onAction, isSuccess: false);

    /// <summary>以成功样式反馈一项已经完成的操作。</summary>
    public static void ShowSuccess(string message) => ShowCore(message, null, null, isSuccess: true);

    /// <summary>按实际保存类型显示成功反馈，可放在原结果卡位置。</summary>
    /// <param name="kind">已保存词条的类型。</param>
    /// <param name="origin">原结果卡左上角的物理坐标，为空时放在主屏右下角。</param>
    public static void ShowNoteSaved(NoteKind kind, ScreenPoint? origin = null) =>
        ShowCore("已保存到" + NoteKinds.Display(kind) + "本", null, null, isSuccess: true, origin: origin);

    private static void ShowCore(string message, string? actionLabel, Action? onAction, bool isSuccess,
        ScreenPoint? origin = null)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        Current?.Close();
        var toast = new ToastWindow(message, actionLabel, onAction, isSuccess);
        Current = toast;
        if (origin is { } point) toast.PlaceAtOrigin(point);
        else toast.PlaceAtBottomRight();
        toast.Show();
        toast.UpdateCountdown();
    }

    private void StartCountdown()
    {
        _resumedAt = Stopwatch.GetTimestamp();
        _timer.Interval = _remaining;
        _timer.Start();
    }

    private void UpdateCountdown()
    {
        if (!IsVisible) return;
        // 悬停与键盘操作共享停表条件；从鼠标切到键盘时不能重新开始倒数。
        if (ToastCard.IsMouseOver || IsKeyboardFocusWithin)
        {
            if (!_timer.IsEnabled) return;
            _timer.Stop();
            _remaining -= Stopwatch.GetElapsedTime(_resumedAt);
            if (_remaining < MinimumRemaining) _remaining = MinimumRemaining;
            return;
        }

        if (!_timer.IsEnabled) StartCountdown();
    }

    private void PlaceAtBottomRight()
    {
        // v215：先测卡片再显示，避开 ContentRendered 时才移动窗口造成的首帧跳动。
        // 全局提示用主屏工作区，位置不会随光标跨屏跳动。
        var area = SystemParameters.WorkArea;
        var size = MeasureCard(area.Width - 2 * ScreenInset, double.PositiveInfinity);
        Left = area.Right - size.Width - ScreenInset;
        Top = Math.Max(area.Top, area.Bottom - size.Height - ScreenInset);
    }

    private void PlaceAtOrigin(ScreenPoint origin)
    {
        var monitor = MonitorWorkArea.ForPoint(origin);
        var area = monitor.WorkPhysical;
        var size = MeasureCard(monitor.Width, monitor.Height);
        var width = (int)Math.Ceiling(size.Width * monitor.ScaleX);
        var height = (int)Math.Ceiling(size.Height * monitor.ScaleY);
        var x = Math.Clamp(origin.X, area.X, Math.Max(area.X, area.X + area.Width - width));
        var y = Math.Clamp(origin.Y, area.Y, Math.Max(area.Y, area.Y + area.Height - height));

        // 原坐标与工作区是目标屏的物理像素。先定位隐藏句柄，避免 WPF 用主屏 DPI 换算或露出错位首帧。
        new WindowInteropHelper(this).EnsureHandle();
        MonitorWorkArea.SetPhysicalPosition(this, x, y);
    }

    private Size MeasureCard(double availableWidth, double availableHeight)
    {
        MaxWidth = Math.Min(MaxWidth, availableWidth);
        MaxHeight = Math.Min(MaxHeight, availableHeight);
        ToastCard.Measure(new Size(MaxWidth, MaxHeight));
        return ToastCard.DesiredSize;
    }

    private void Toast_MousePresenceChanged(object sender, MouseEventArgs e) => UpdateCountdown();

    private void Toast_KeyboardFocusChanged(object sender, DependencyPropertyChangedEventArgs e) => UpdateCountdown();

    private void Toast_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || !IsKeyboardFocusWithin) return;
        e.Handled = true;
        Close();
    }

    // 先关窗再执行动作：动作里可能弹出别的窗口，让它落在提示条已经腾开的位置上
    private void Action_Click(object sender, RoutedEventArgs e)
    {
        var action = _onAction;
        Close();
        action?.Invoke();
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    protected override void OnClosed(EventArgs e)
    {
        _timer.Stop();
        if (ReferenceEquals(Current, this)) Current = null;
        base.OnClosed(e);
    }
}
