using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace FastTranslation.App;

/// <summary>
/// 右下角的非模态提示条：一句话反馈，可带一个动作按钮，几秒后自己消失。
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
            // 薄荷色只用于已经成功的操作，失败提示与引导按钮走中性色。
            ToastCard.SetResourceReference(Border.BackgroundProperty, "GradeKnownFillBrush");
            ToastCard.SetResourceReference(Border.BorderBrushProperty, "GradeKnownBorderBrush");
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

    private static void ShowCore(string message, string? actionLabel, Action? onAction, bool isSuccess)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        Current?.Close();
        var toast = new ToastWindow(message, actionLabel, onAction, isSuccess);
        Current = toast;
        toast.ShowAtBottomRight();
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

    private void ShowAtBottomRight()
    {
        // v215：先测卡片再显示，避开 ContentRendered 时才移动窗口造成的首帧跳动。
        // 全局提示用主屏工作区，位置不会随光标跨屏跳动。
        var area = SystemParameters.WorkArea;
        MaxWidth = Math.Min(MaxWidth, area.Width - 2 * ScreenInset);
        ToastCard.Measure(new Size(MaxWidth, double.PositiveInfinity));
        Left = area.Right - ToastCard.DesiredSize.Width - ScreenInset;
        Top = Math.Max(area.Top, area.Bottom - ToastCard.DesiredSize.Height - ScreenInset);
        Show();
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
