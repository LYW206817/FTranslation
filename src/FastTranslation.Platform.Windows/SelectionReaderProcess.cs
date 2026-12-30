using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using FastTranslation.Core;

namespace FastTranslation.Platform.Windows;

internal sealed record SelectionQuery(ScreenPoint Point, long Window, uint ProcessId, string ProcessName,
    ScreenPoint? DragStart = null, bool Focused = false, bool RequireTextTarget = false,
    bool PreferDocument = false, bool CopyFocus = false)
{
    internal CapturedSelection Failed(CaptureEmptyReason reason) =>
        CapturedSelection.Empty(Point) with { SourceProcessName = ProcessName, SourceProcessId = ProcessId, Failure = reason };

    internal bool IsCurrent => Window != 0 && ProcessId != 0 && ProcessId == WindowPrivilege.ProcessId(Window);
}

/// <summary>
/// 仅在常规名额已被超时查询占满时，下一次新操作才启用一个短命、同权限的只读进程。
/// 不向命令行、文件或公共命名管道写入选区；子进程不启动钩子、网络、剪贴板或写回。
/// </summary>
public static class SelectionReaderProcess
{
    private const string Switch = "--read-selection-once";
    private const int MaxResponseBytes = 8 * 1024 * 1024;
    private static int ReaderActive;

    internal static async Task<CapturedSelection> ReadAsync(SelectionQuery query, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Interlocked.CompareExchange(ref ReaderActive, 1, 0) != 0)
            return query.Failed(CaptureEmptyReason.ReadTimeout);

        // 匿名管道由同步句柄支持。调用者限时返回，清理完本次子进程才允许再次进入。
        var read = Task.Run(() =>
        {
            try { return ReadOnce(query, cancellationToken); }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or Win32Exception
                or JsonException or UnauthorizedAccessException)
            {
                WindowsSelectionCapture.Diag("UIA recovery failed: " + ex.GetType().Name);
                return query.Failed(CaptureEmptyReason.ReadTimeout);
            }
            finally { Volatile.Write(ref ReaderActive, 0); }
        }, CancellationToken.None);
        return await read.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private static CapturedSelection ReadOnce(SelectionQuery query, CancellationToken cancellationToken)
    {
        var path = Environment.ProcessPath;
        if (!query.IsCurrent || !string.Equals(Path.GetFileName(path), "FastTranslation.exe", StringComparison.OrdinalIgnoreCase))
            return query.Failed(CaptureEmptyReason.SourceChanged);

        cancellationToken.ThrowIfCancellationRequested();
        using var worker = Process.Start(new ProcessStartInfo(path!, Switch)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true,
            WorkingDirectory = AppContext.BaseDirectory,
        }) ?? throw new InvalidOperationException("Could not start selection reader.");
        using var registration = cancellationToken.Register(() => Stop(worker));
        try
        {
            Write(worker.StandardInput.BaseStream, query, 4096);
            var result = Read<CapturedSelection>(worker.StandardOutput.BaseStream, MaxResponseBytes);
            cancellationToken.ThrowIfCancellationRequested();
            return query.IsCurrent && result.SourceProcessId == query.ProcessId
                && (result.SourceWindowHandle == 0 || result.SourceWindowHandle == query.Window)
                ? result : query.Failed(CaptureEmptyReason.SourceChanged);
        }
        finally
        {
            if (!worker.WaitForExit(150)) Stop(worker);
            worker.WaitForExit();
        }
    }

    private static void Stop(Process worker)
    {
        try { if (!worker.HasExited) worker.Kill(); }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { }
    }

    /// <summary>由桌面程序在单实例、登录和网络初始化之前调用。只接受本程序创建的匿名管道。</summary>
    public static bool TryRun(string[] args)
    {
        if (args is not [Switch]) return false;
        try
        {
            if (!IsOwnPipe(-10, out var input) || !IsOwnPipe(-11, out var output) || input != output) return true;
            using var parent = Process.GetProcessById((int)input);
            using var self = Process.GetCurrentProcess();
            if (parent.SessionId != self.SessionId || !string.Equals(parent.MainModule?.FileName,
                Environment.ProcessPath, StringComparison.OrdinalIgnoreCase) || WindowPrivilege.Inspect(input) is
                WindowAccess.Higher or WindowAccess.Unknown || (WindowPrivilege.Inspect(input) == WindowAccess.Elevated) != WindowPrivilege.IsElevated)
                return true;
            // 即使父进程意外退出，也不让失去响应的第三方控件留下常驻进程。
            using var expiry = new Timer(_ => Environment.Exit(1), null, TimeSpan.FromSeconds(5), Timeout.InfiniteTimeSpan);
            using var source = Console.OpenStandardInput();
            using var target = Console.OpenStandardOutput();
            var query = Read<SelectionQuery>(source, 4096);
            var selection = WindowsSelectionCapture.ReadQuery(new UiaSelectionReader(), query, CancellationToken.None);
            Write(target, selection, MaxResponseBytes);
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or JsonException or InvalidOperationException
            or Win32Exception or UnauthorizedAccessException || UiaEditor.IsProviderError(ex))
        {
            // 进程消失或管道关闭时不改读焦点，父进程按取词失败处理。
        }
        return true;
    }

    private static bool IsOwnPipe(int channel, out uint owner) =>
        GetNamedPipeServerProcessId(GetStdHandle(channel), out owner) && owner != 0 && owner != Environment.ProcessId;

    private static void Write<T>(Stream stream, T message, int limit)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(message);
        if (bytes.Length > limit) throw new IOException("Selection message too large.");
        stream.Write(BitConverter.GetBytes(bytes.Length));
        stream.Write(bytes);
        stream.Flush();
    }

    private static T Read<T>(Stream stream, int limit)
    {
        Span<byte> prefix = stackalloc byte[sizeof(int)];
        stream.ReadExactly(prefix);
        var length = BitConverter.ToInt32(prefix);
        if (length <= 0 || length > limit) throw new IOException("Invalid selection message.");
        var bytes = new byte[length];
        stream.ReadExactly(bytes);
        return JsonSerializer.Deserialize<T>(bytes) ?? throw new JsonException("Empty selection message.");
    }

    [DllImport("kernel32.dll")]
    private static extern nint GetStdHandle(int channel);

    [DllImport("kernel32.dll")]
    private static extern bool GetNamedPipeServerProcessId(nint pipe, out uint pid);
}
