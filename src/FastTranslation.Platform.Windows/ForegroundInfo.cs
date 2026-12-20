using System.Diagnostics;

namespace FastTranslation.Platform.Windows;

/// <summary>取词、保存笔记和排除应用共用的窗口进程名查询。</summary>
public static class ForegroundInfo
{
    /// <summary>返回当前前台窗口的进程名，进程已退出或不可访问时返回空串。</summary>
    public static string ProcessName() => ProcessNameOf(null);

    internal static string ProcessNameOf(long? sourceWindow)
    {
        try
        {
            // 仅主动查询前台时才允许回退。选区可能来自已消失的窗口，不能套用另一个应用的排除规则。
            var hwnd = sourceWindow is { } handle ? (IntPtr)handle : NativeMethods.GetForegroundWindow();
            if (hwnd == IntPtr.Zero) return string.Empty;
            NativeMethods.GetWindowThreadProcessId(hwnd, out var pid);
            if (pid == 0) return string.Empty;
            using var process = Process.GetProcessById((int)pid);
            return process.ProcessName;
        }
        catch (Exception)
        {
            // 窗口、进程和跨进程读取权限都可能在两次系统调用之间失效。
            return string.Empty;
        }
    }
}
