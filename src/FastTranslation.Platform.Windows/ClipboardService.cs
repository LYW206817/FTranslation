using System.Runtime.InteropServices;
using ComDataObject = System.Runtime.InteropServices.ComTypes.IDataObject;
using Wpf = System.Windows;

namespace FastTranslation.Platform.Windows;

/// <summary>
/// T9：剪贴板兜底方案。向源窗口发送 Ctrl+C，并轮询剪贴板的
/// 序列号；之后恢复原来的纯文本内容。
/// 拒绝终端类宿主是调用方的责任(Ctrl+C = SIGINT)。
/// </summary>
public static class ClipboardService
{
    internal static SemaphoreSlim OperationGate { get; } = new(1, 1);

    /// <summary>取消选区并不代表已恢复剪贴板；管理员重启必须等到复制或写回真正收尾。</summary>
    public static bool HasPendingOperation => OperationGate.CurrentCount == 0;

    internal static bool SendCopyToSource(long sourceWindowHandle)
    {
        try
        {
            var fg = NativeMethods.GetForegroundWindow();
            WindowsSelectionCapture.Diag($"copy fallback: fg=0x{fg.ToInt64():X} src=0x{sourceWindowHandle:X} match={fg == (IntPtr)sourceWindowHandle}");
            if (fg != (IntPtr)sourceWindowHandle) return false;
        }
        catch { return false; }

        // 先松开修饰键，避免 Ctrl+C 被残留的 Alt 等键吞掉
        ReleaseModifier(0x12); // VK_MENU(Alt 键)
        ReleaseModifier(0x10); // VK_SHIFT(Shift 键)
        ReleaseModifier(0x11); // VK_CONTROL(Ctrl 键)

        var inputs = new[]
        {
            Input.Key(NativeMethods.VK_CONTROL, down: true),
            Input.Key(NativeMethods.VK_C, down: true),
            Input.Key(NativeMethods.VK_C, down: false),
            Input.Key(NativeMethods.VK_CONTROL, down: false),
        };
        return NativeMethods.SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<NativeMethods.INPUT>()) == inputs.Length;
    }

    private static void ReleaseModifier(ushort vk)
    {
        var up = Input.Key(vk, down: false);
        NativeMethods.SendInput(1, new[] { up }, Marshal.SizeOf<NativeMethods.INPUT>());
    }

    /// <summary>在 STA 线程上保存各格式的实际内容。无法完整备份时返回 null。</summary>
    public static System.Windows.IDataObject? SnapshotClipboard()
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                // GetDataObject 可能只返回延迟读取的 OLE 代理。Ctrl+C 后再读取它已经太迟。
                var formats = Wpf.Clipboard.GetDataObject()?.GetFormats(autoConvert: false) ?? [];
                if (!NativeMethods.OpenClipboard(IntPtr.Zero)) continue;
                try { return ClipboardSnapshot.Capture(formats); }
                finally { NativeMethods.CloseClipboard(); }
            }
            catch (COMException) when (attempt < 2) { Thread.Sleep(40); }
            catch { return null; }
        }
        return null;
    }

    public static void RestoreClipboard(System.Windows.IDataObject? data)
    {
        if (data is null) return;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try { Wpf.Clipboard.SetDataObject(data); return; }
            catch (COMException) when (attempt < 2) { Thread.Sleep(40); }
            catch (COMException)
            {
                WindowsSelectionCapture.Diag("copy fallback: clipboard restore was unavailable");
                return;
            }
        }
    }

    public static uint GetSequence() => NativeMethods.GetClipboardSequenceNumber();

    internal static TemporaryClipboardText? TryStageText(string text)
    {
        var before = GetSequence();
        try
        {
            var source = Wpf.Clipboard.GetDataObject();
            var formats = source?.GetFormats(autoConvert: false) ?? [];
            if (formats.Any(format => !IsPlainTextFormat(format)))
            {
                return null;
            }

            var previous = source?.GetData(Wpf.DataFormats.UnicodeText) as string;
            if ((formats.Length > 0 && previous is null) || GetSequence() != before)
            {
                return null;
            }

            var owner = new Wpf.DataObject(Wpf.DataFormats.UnicodeText, text);
            return TrySetClipboardOnce(owner) ? new TemporaryClipboardText(owner, previous) : null;
        }
        catch (ExternalException)
        {
            // 剪贴板正被别的进程使用时，写回仍可走无需暂存的 Unicode 输入。
            return null;
        }
    }

    internal static bool IsPlainTextFormat(string format) =>
        format is "UnicodeText" or "Text" or "OEMText" or "System.String" or "Locale";

    internal sealed class TemporaryClipboardText(Wpf.DataObject owner, string? previous)
    {
        // 用与 OleSetClipboard 相同的 COM 封送核验，WPF 仅识别它自己包装的对象。
        internal bool IsCurrent => NativeMethods.OleIsCurrentClipboard(owner) == 0;

        internal void Restore()
        {
            try
            {
                // v201: 延时期间用户可能已重新复制。检查 OLE 所有权，避免把新内容覆盖掉。
                if (!IsCurrent) return;
                if (previous is null)
                {
                    TrySetClipboardOnce(null);
                    return;
                }
                var restored = new Wpf.DataObject(Wpf.DataFormats.UnicodeText, previous);
                if (TrySetClipboardOnce(restored) && NativeMethods.OleIsCurrentClipboard(restored) == 0)
                {
                    NativeMethods.OleFlushClipboard();
                }
            }
            catch (ExternalException)
            {
                // 其他进程正在操作剪贴板时不再重试覆盖，用户的新操作优先。
            }
        }
    }

    // WPF 的写入封装在剪贴板被占用时会长时间重试。只尝试一次，避免覆盖用户稍后完成的复制。
    private static bool TrySetClipboardOnce(ComDataObject? data) => NativeMethods.OleSetClipboard(data) == 0;

    /// <summary>通过 SendInput 发送 Ctrl+C(前台窗口必须已经是源窗口)。</summary>
    public static bool SendCtrlC() => SendCopyToSource(NativeMethods.GetForegroundWindow());

    /// <summary>用 Win32 轮询新的剪贴板文本(不需要 STA/WPF——任意线程都安全)。
    /// 超时内序列号始终没有前进时返回 null。</summary>
    public static string? PollNewTextWin32(int timeoutMs, uint beforeSeq)
        => PollClipboardChange(timeoutMs, beforeSeq, null)?.Text;

    internal static ClipboardCopy? PollSourceCopy(int timeoutMs, uint beforeSeq, long sourceWindowHandle)
        => PollClipboardChange(timeoutMs, beforeSeq, sourceWindowHandle);

    internal sealed record ClipboardCopy(string? Text, uint Sequence)
    {
        internal void RestoreIfCurrent(System.Windows.IDataObject? backup, long sourceWindowHandle)
        {
            if (backup is null) return;
            var data = backup.GetFormats(autoConvert: false).Length == 0
                ? null : backup as ComDataObject ?? new Wpf.DataObject(backup);
            if (Sequence != GetSequence() || !ClipboardBelongsTo(sourceWindowHandle)) return;
            if (TrySetClipboardOnce(data) && data is not null && NativeMethods.OleIsCurrentClipboard(data) == 0)
                NativeMethods.OleFlushClipboard();
        }
    }

    private static ClipboardCopy? PollClipboardChange(int timeoutMs, uint beforeSeq, long? sourceWindowHandle)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        ClipboardCopy? lastCopy = null;
        while (Environment.TickCount64 < deadline)
        {
            // 复制通常几十毫秒内完成；短间隔轮询让点击「复制」尽可能接近直接 Ctrl+C 的手感。
            Thread.Sleep(15);
            var sequence = GetSequence();
            if (sequence == beforeSeq) continue;
            if (sourceWindowHandle is { } source && !ClipboardBelongsTo(source)) return null;
            var text = TryGetTextWin32();
            if (sequence != GetSequence()) continue;
            lastCopy = new ClipboardCopy(text, sequence);
            if (!string.IsNullOrEmpty(text)) return lastCopy;
        }
        return lastCopy;
    }

    private static bool ClipboardBelongsTo(long sourceWindowHandle)
    {
        var owner = NativeMethods.GetClipboardOwner();
        if (owner == IntPtr.Zero) return false;
        // OLE 可用同进程的隐藏窗口作为所有者，直接比较 HWND 会误拒绝正规复制。
        NativeMethods.GetWindowThreadProcessId(owner, out var ownerProcess);
        NativeMethods.GetWindowThreadProcessId((IntPtr)sourceWindowHandle, out var sourceProcess);
        return ownerProcess != 0 && ownerProcess == sourceProcess;
    }

    private static string? TryGetTextWin32()
    {
        if (!NativeMethods.OpenClipboard(IntPtr.Zero)) return null;
        try
        {
            var handle = NativeMethods.GetClipboardData(13 /* CF_UNICODETEXT，Unicode 文本格式 */);
            if (handle == IntPtr.Zero) return null;
            var ptr = NativeMethods.GlobalLock(handle);
            if (ptr == IntPtr.Zero) return null;
            try { return Marshal.PtrToStringUni(ptr); }
            finally { NativeMethods.GlobalUnlock(handle); }
        }
        finally { NativeMethods.CloseClipboard(); }
    }

    public static string? TryGetText()
    {
        // Clipboard.GetDataObject 必须在 STA 线程上运行；本方法由 UI 线程
        // 或专用 STA 工作线程调用。WPF 的 Clipboard 在 CLIPBRD_E_CANT_OPEN 时会内部重试。
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                if (!Wpf.Clipboard.ContainsText()) return null;
                var text = Wpf.Clipboard.GetText(Wpf.TextDataFormat.UnicodeText);
                return text;
            }
            catch (COMException) when (attempt < 2)
            {
                Thread.Sleep(40);
            }
            catch
            {
                return null;
            }
        }
        return null;
    }

    /// <summary>
    /// 用 Win32 剪贴板 API 直接写入 Unicode 文本。WPF 的 Clipboard.SetText 在剪贴板
    /// 被占用时会按 OLE 默认节奏阻塞重试(可长达数秒)，界面表现为转圈/复制失灵；
    /// 这里改为最多 6 次、每次 12ms 的短重试，失败抛出 COMException 由调用方提示。
    /// </summary>
    public static void SetText(string text)
    {
        for (var attempt = 0; attempt < 6; attempt++)
        {
            if (TrySetTextOnce(text)) return;
            if (attempt < 5) Thread.Sleep(12);
        }
        throw new COMException("剪贴板被占用");
    }

    private static bool TrySetTextOnce(string text)
    {
        var bytes = (nuint)((text.Length + 1) * 2);
        var handle = NativeMethods.GlobalAlloc(0x0002 /* GMEM_MOVEABLE */, bytes);
        if (handle == IntPtr.Zero) return false;
        try
        {
            var ptr = NativeMethods.GlobalLock(handle);
            if (ptr == IntPtr.Zero) return false;
            try
            {
                Marshal.Copy(text.ToCharArray(), 0, ptr, text.Length);
                Marshal.WriteInt16(ptr, text.Length * 2, 0);
            }
            finally { NativeMethods.GlobalUnlock(handle); }

            if (!NativeMethods.OpenClipboard(IntPtr.Zero)) return false;
            try
            {
                if (!NativeMethods.EmptyClipboard()) return false;
                if (NativeMethods.SetClipboardData(13 /* CF_UNICODETEXT */, handle) == IntPtr.Zero) return false;
                handle = IntPtr.Zero; // 所有权已交给系统
                return true;
            }
            finally { NativeMethods.CloseClipboard(); }
        }
        finally
        {
            if (handle != IntPtr.Zero) NativeMethods.GlobalFree(handle);
        }
    }
}

internal static class Input
{
    public static NativeMethods.INPUT Key(ushort vk, bool down) => new()
    {
        type = NativeMethods.INPUT_KEYBOARD,
        u = new NativeMethods.INPUTUNION
        {
            ki = new NativeMethods.KEYBDINPUT
            {
                wVk = vk,
                dwFlags = down ? 0u : NativeMethods.KEYEVENTF_KEYUP,
            },
        },
    };
}
