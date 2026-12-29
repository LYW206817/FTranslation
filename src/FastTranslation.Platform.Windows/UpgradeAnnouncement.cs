using System.IO;
using System.Security;
using FastTranslation.Core;
using Microsoft.Win32;

namespace FastTranslation.Platform.Windows;

/// <summary>等待主窗确认显示的升级公告。未显示就释放时保留待提示记录，下次启动可重试。</summary>
public sealed class UpgradeAnnouncement : IDisposable
{
    private const string Location = @"Software\FastTranslation\ReleaseNotes";
    private const string Pending = "Pending";
    private const string Shown = "Shown";
    private readonly string _location;
    private readonly string _receipt;
    private readonly ReleaseVersion _running;
    private Mutex? _claim;

    private UpgradeAnnouncement(string location, string receipt, ReleaseVersion running, Mutex claim)
    {
        _location = location;
        _receipt = receipt;
        _running = running;
        _claim = claim;
    }

    /// <summary>仅供正式安装版首次进入主窗时调用。静默启动放弃本次提示，读写失败时保留铃铛。</summary>
    public static UpgradeAnnouncement? TryPrepare(ReleaseVersion running, bool canInterrupt) =>
        TryPrepare(running, canInterrupt, Location);

    internal static UpgradeAnnouncement? TryPrepare(ReleaseVersion running, bool canInterrupt, string location)
    {
        Mutex? claim = null;
        try
        {
            using var hive = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64);
            using var key = hive.OpenSubKey(location, writable: true);
            if (key is null) return null;

            // HKCU 跨会话共享。只借用命名对象的生存期防重，不等待 UI 线程，也不留下崩溃后的锁。
            claim = new Mutex(false, location.Replace('\\', '.'),
                new NamedWaitHandleOptions { CurrentUserOnly = true, CurrentSessionOnly = false }, out var first);
            if (!first) return null;
            var receipt = Read(key, Pending);
            if (receipt is not { Length: > 0 and <= 96 } || receipt.Split('|') is not [var from, var to]
                || !ReleaseVersion.TryParse(to, out var target) || target != running) return null;

            // 静默跳过、同版修复及降级都不算展示。旧客户端没有历史版本时不能推断从 0 升级。
            if (!canInterrupt || !ReleaseVersion.TryParse(from, out var before) || before == ReleaseVersion.None
                || !running.IsNewerThan(before) || AlreadyShown(key, running))
            {
                ClearIfMatching(key, receipt);
                return null;
            }

            var prepared = new UpgradeAnnouncement(location, receipt, running, claim);
            claim = null;
            return prepared;
        }
        catch (Exception ex) when (IsStorageError(ex)) { return null; }
        finally { claim?.Dispose(); }
    }

    /// <summary>公告首帧提交后确认。先写已展示版本，避免清理中断导致下次重复弹出。</summary>
    public void ConfirmDisplayed()
    {
        if (_claim is null) return;
        try
        {
            using var hive = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64);
            using var key = hive.OpenSubKey(_location, writable: true);
            if (key is null || Read(key, Pending) != _receipt) return;
            if (!AlreadyShown(key, _running))
                key.SetValue(Shown, _running.ToString(), RegistryValueKind.String);
            ClearIfMatching(key, _receipt);
        }
        catch (Exception ex) when (IsStorageError(ex)) { /* 未写入 Shown 时保留待提示记录。 */ }
        finally { Dispose(); }
    }

    private static bool AlreadyShown(RegistryKey key, ReleaseVersion running) =>
        ReleaseVersion.TryParse(Read(key, Shown), out var last) && !running.IsNewerThan(last);

    private static string? Read(RegistryKey key, string name) =>
        key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;

    private static void ClearIfMatching(RegistryKey key, string receipt)
    {
        if (Read(key, Pending) == receipt) key.DeleteValue(Pending, throwOnMissingValue: false);
    }

    private static bool IsStorageError(Exception ex) =>
        ex is IOException or SecurityException or UnauthorizedAccessException or ArgumentException
            or InvalidOperationException or WaitHandleCannotBeOpenedException;

    /// <summary>释放本次展示资格，不改动尚未确认的记录。</summary>
    public void Dispose() => Interlocked.Exchange(ref _claim, null)?.Dispose();
}
