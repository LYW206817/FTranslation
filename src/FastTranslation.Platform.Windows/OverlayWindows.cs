using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;

namespace FastTranslation.Platform.Windows;

/// <summary>划词浮层共用的窗口策略；焦点和尺寸仍由各自的内容决定。</summary>
internal static class OverlayWindows
{
    /// <summary>未激活的浮层收不到键盘事件。仅在可见期间查看 Esc，按键仍交由原应用处理。</summary>
    internal static void DismissOnEscape(Window window, Action dismiss)
    {
        const int escape = 0x1B;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(40) };
        timer.Tick += (_, _) =>
        {
            if (window.IsVisible && NativeMethods.GetAsyncKeyState(escape) < 0) dismiss();
        };
        window.IsVisibleChanged += (_, _) =>
        {
            if (window.IsVisible) timer.Start();
            else timer.Stop();
        };
    }

    internal static Window Create(FrameworkElement content, SizeToContent sizeToContent)
    {
        var window = new Window
        {
            WindowStyle = WindowStyle.None,
            AllowsTransparency = true,
            ShowInTaskbar = false,
            ShowActivated = false,
            Topmost = true,
            SizeToContent = sizeToContent,
            FontFamily = FtTheme.UiFont,
            Content = content,
        };
        FtTheme.Attach(window);
        window.SourceInitialized += OnSourceInitialized;
        return window;
    }

    private static void OnSourceInitialized(object? sender, EventArgs args)
    {
        // 预热与首次 Show 都会创建 HWND；必须在这里设置扩展样式，不能等到首次点击才阻止抢焦点。
        if (sender is not Window window) return;
        var hwnd = new WindowInteropHelper(window).Handle;
        var style = NativeMethods.GetWindowLong(hwnd, NativeMethods.GWL_EXSTYLE);
        NativeMethods.SetWindowLong(hwnd, NativeMethods.GWL_EXSTYLE,
            style | NativeMethods.WS_EX_NOACTIVATE | NativeMethods.WS_EX_TOOLWINDOW | NativeMethods.WS_EX_TOPMOST);
        HwndSource.FromHwnd(hwnd)?.AddHook(PreventActivation);
    }

    private static IntPtr PreventActivation(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg != NativeMethods.WM_MOUSEACTIVATE) return IntPtr.Zero;
        handled = true;
        return (IntPtr)NativeMethods.MA_NOACTIVATE;
    }
}
