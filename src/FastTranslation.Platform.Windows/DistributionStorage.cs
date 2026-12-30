using Microsoft.Win32;

namespace FastTranslation.Platform.Windows;

// 安装器和应用均按用户运行，只在 HKCU 中交接一次性事件。和账号配置、设备标识及漫游设置分开。
internal interface IDistributionStorage
{
    string? Get(string key);
    void Set(string key, string? value);
    IReadOnlyList<string> Pending();
    void ClearPending();
}

internal sealed class DistributionStorage : IDistributionStorage
{
    private const string Root = @"Software\FastTranslation\Statistics";
    private const string Queue = Root + @"\Pending";

    private static string Location(string key) => key.Contains('.') ? Queue : Root;

    public string? Get(string key)
    {
        using var hive = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64);
        using var reg = hive.OpenSubKey(Location(key));
        return reg?.GetValue(key, null, RegistryValueOptions.DoNotExpandEnvironmentNames) switch
        {
            null => null,
            int flag when key == "Enabled" && flag == 1 => "1",
            _ when key == "Enabled" => "0",
            string text => text,
            _ => null,
        };
    }

    public void Set(string key, string? value)
    {
        using var hive = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64);
        using var reg = hive.CreateSubKey(Location(key), writable: true);
        if (value is null) reg.DeleteValue(key, throwOnMissingValue: false);
        else if (key == "Enabled") reg.SetValue(key, value == "1" ? 1 : 0, RegistryValueKind.DWord);
        else reg.SetValue(key, value, RegistryValueKind.String);
    }

    public IReadOnlyList<string> Pending()
    {
        using var hive = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64);
        using var reg = hive.OpenSubKey(Queue);
        return reg?.GetValueNames() ?? [];
    }

    public void ClearPending()
    {
        using var hive = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64);
        hive.DeleteSubKeyTree(Queue, throwOnMissingSubKey: false);
    }
}
