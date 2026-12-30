using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security;

namespace FastTranslation.Platform.Windows;

public enum ElevationResult { Ready, Canceled, Busy, Failed }

/// <summary>
/// 用户单次请求以管理员身份重启。只启动当前 exe，绝不转发原命令行、凭据或设置。
/// 旧实例保留互斥体，直到同一用户的新进程已就绪且界面确认没有新增任务。
/// </summary>
public static class ElevationHandoff
{
    private const string Switch = "--elevated-once";
    private const int CanceledByUser = 1223;
    private static string EventName(Guid id, string step) => $@"Local\FastTranslation.Elevation.{id:N}.{step}";

    public static Task<ElevationResult> RequestAsync(Func<bool> canRestart) =>
        WindowPrivilege.IsElevated || Environment.ProcessPath is not { } path
            ? Task.FromResult(ElevationResult.Failed)
            : RequestAsync(path, canRestart, Process.Start);

    internal static async Task<ElevationResult> RequestAsync(string path, Func<bool> canRestart,
        Func<ProcessStartInfo, Process?> start)
    {
        if (!canRestart()) return ElevationResult.Busy;
        if (!Path.IsPathFullyQualified(path)
            || !string.Equals(Path.GetFileName(path), "FastTranslation.exe", StringComparison.OrdinalIgnoreCase))
            return ElevationResult.Failed;

        var id = Guid.NewGuid();
        try
        {
            // 事件由普通权限父进程创建，提升后的同用户子进程负责打开，避免反向访问高权限对象。
            using var ready = new EventWaitHandle(false, EventResetMode.AutoReset, EventName(id, "ready"));
            using var proceed = new EventWaitHandle(false, EventResetMode.AutoReset, EventName(id, "proceed"));
            using var cancel = new EventWaitHandle(false, EventResetMode.AutoReset, EventName(id, "cancel"));
            using var child = start(new ProcessStartInfo(path)
            {
                UseShellExecute = true, Verb = "runas", WorkingDirectory = Path.GetDirectoryName(path)!,
                ArgumentList = { Switch, Environment.ProcessId.ToString(CultureInfo.InvariantCulture), id.ToString("N") },
            });
            if (child is null || !await Task.Run(() => WaitForChild(ready, child)) || child.HasExited)
            {
                cancel.Set();
                return ElevationResult.Failed;
            }
            // 重新回到 WPF 线程复核，期间用户可能启动了翻译、同传或编辑了设置。
            if (!canRestart())
            {
                cancel.Set();
                return ElevationResult.Busy;
            }
            proceed.Set();
            return ElevationResult.Ready;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == CanceledByUser) { return ElevationResult.Canceled; }
        catch (Exception ex) when (IsHandoffError(ex)) { return ElevationResult.Failed; }
    }

    private static bool WaitForChild(WaitHandle ready, Process child)
    {
        var clock = Stopwatch.StartNew();
        while (!child.HasExited && clock.Elapsed < TimeSpan.FromSeconds(15))
            if (ready.WaitOne(100)) return true;
        return false;
    }

    /// <summary>普通启动直接通过。只有真实已提升且校验通过的子进程才等待原实例落盘并退出。</summary>
    public static bool CanStart(string[] args)
    {
        if (args is not [Switch, ..]) return true;
        if (!WindowPrivilege.IsElevated || args.Length != 3
            || !int.TryParse(args[1], NumberStyles.None, CultureInfo.InvariantCulture, out var pid)
            || pid <= 0 || pid == Environment.ProcessId || !Guid.TryParseExact(args[2], "N", out var id)) return false;
        try
        {
            using var parent = Process.GetProcessById(pid);
            using var self = Process.GetCurrentProcess();
            if (parent.SessionId != self.SessionId || !WindowPrivilege.IsSameUser((uint)pid)
                || !string.Equals(parent.MainModule?.FileName, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase)
                || parent.HasExited) return false;
            using var ready = EventWaitHandle.OpenExisting(EventName(id, "ready"));
            using var proceed = EventWaitHandle.OpenExisting(EventName(id, "proceed"));
            using var cancel = EventWaitHandle.OpenExisting(EventName(id, "cancel"));
            ready.Set();
            // 必须等到旧进程完整退出，不能在它尚未保存设置或释放热键时进入单实例逻辑。
            return WaitHandle.WaitAny([proceed, cancel], TimeSpan.FromSeconds(30)) == 0 && parent.WaitForExit(120_000);
        }
        catch (Exception ex) when (IsHandoffError(ex)) { return false; }
    }

    private static bool IsHandoffError(Exception ex) => ex is InvalidOperationException or UnauthorizedAccessException
        or IOException or WaitHandleCannotBeOpenedException or Win32Exception or ArgumentException or SecurityException;
}
