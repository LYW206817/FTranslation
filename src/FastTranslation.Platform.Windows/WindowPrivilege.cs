using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace FastTranslation.Platform.Windows;

/// <summary>仅查询进程令牌的完整性级别。进程退出或无法读取时，不能推断对方是管理员。</summary>
public static class WindowPrivilege
{
    private const uint QueryLimitedInformation = 0x1000;
    private const uint TokenQuery = 8;
    private const int TokenIntegrityLevel = 25;
    private const int High = 0x3000;
    private static readonly int? Current = ReadLevel((uint)Environment.ProcessId);

    public static bool IsElevated => Current >= High;

    internal static uint ProcessId(long window)
    {
        NativeMethods.GetWindowThreadProcessId((nint)window, out var pid);
        return pid;
    }

    internal static WindowAccess Inspect(uint pid) =>
        Classify(Current, pid == Environment.ProcessId ? Current : ReadLevel(pid));

    internal static WindowAccess Classify(int? own, int? target)
    {
        if (own is null || target is null) return WindowAccess.Unknown;
        if (target > own) return WindowAccess.Higher;
        return target >= High ? WindowAccess.Elevated : WindowAccess.Normal;
    }

    internal static bool IsSameUser(uint pid)
    {
        using var process = OpenProcess(QueryLimitedInformation, false, pid);
        if (process.IsInvalid || !OpenProcessToken(process, TokenQuery, out var token)) return false;
        using (token)
        using (var self = WindowsIdentity.GetCurrent())
        {
            var size = IntPtr.Size * 2 + SecurityIdentifier.MaxBinaryLength;
            var buffer = Marshal.AllocHGlobal(size);
            try
            {
                return GetTokenInformation(token, 1 /* TokenUser */, buffer, size, out _)
                    && self.User is { } user && user.Equals(new SecurityIdentifier(Marshal.ReadIntPtr(buffer)));
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
    }

    private static int? ReadLevel(uint pid)
    {
        if (pid == 0) return null;
        using var process = OpenProcess(QueryLimitedInformation, false, pid);
        if (process.IsInvalid || !OpenProcessToken(process, TokenQuery, out var token)) return null;
        using (token)
        {
            // TOKEN_MANDATORY_LABEL 首字段是 SID 指针，RID 是 SID 最后一个子授权值。
            var size = IntPtr.Size * 2 + SecurityIdentifier.MaxBinaryLength;
            var buffer = Marshal.AllocHGlobal(size);
            try
            {
                if (!GetTokenInformation(token, TokenIntegrityLevel, buffer, size, out _)) return null;
                var sid = Marshal.ReadIntPtr(buffer);
                var count = Marshal.ReadByte(sid, 1);
                if (count is 0 or > 15) return null;
                return Marshal.ReadInt32(sid, 8 + 4 * (count - 1));
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
    }

    [DllImport("kernel32.dll")]
    private static extern SafeProcessHandle OpenProcess(uint access, bool inheritHandle, uint pid);

    [DllImport("advapi32.dll")]
    private static extern bool OpenProcessToken(SafeProcessHandle process, uint access, out SafeAccessTokenHandle token);

    [DllImport("advapi32.dll")]
    private static extern bool GetTokenInformation(SafeAccessTokenHandle token, int kind, nint data, int size, out int length);
}

internal enum WindowAccess { Unknown, Normal, Elevated, Higher }
