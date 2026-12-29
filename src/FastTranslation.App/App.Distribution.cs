using System.Windows;
using System.Windows.Threading;
using FastTranslation.Platform.Windows;

namespace FastTranslation.App;

public partial class App
{
    private DistributionClient? _distribution;
    private DispatcherTimer? _distributionTimer;
    private string _launchSource = "manual";
    private bool _firstWindowShown;

    internal static DistributionClient? Distribution => (Current as App)?._distribution;

    private void InitializeDistribution(string[] arguments)
    {
        if (!UpdateCoordinator.IsOfficialInstalledCopy()) return;
        _launchSource = arguments switch
        {
            ["--after-setup"] => "setup",
            ["--after-update"] => "update",
            ["--autostart"] => "auto",
            _ => "manual",
        };
        _distribution = new DistributionClient();
        _distributionTimer = new DispatcherTimer(DispatcherPriority.ApplicationIdle)
        {
            Interval = TimeSpan.FromMinutes(5),
        };
        _distributionTimer.Tick += DistributionTimer_Tick;
    }

    internal static void ObserveFirstRender(Window window)
    {
        if (Current is not App { _distribution: not null, _firstWindowShown: false } app) return;
        window.ContentRendered += app.Window_ContentRendered;
    }

    private void Window_ContentRendered(object? sender, EventArgs e)
    {
        if (sender is not Window window) return;
        window.ContentRendered -= Window_ContentRendered;
        if (_firstWindowShown || _reallyExiting || !window.IsVisible || _distribution is null) return;
        _firstWindowShown = true;
        var version = UpdateCoordinator.CurrentVersion.ToString();
        if (_launchSource != "auto" && _distribution.HasUpgradeOffer(version))
        {
            var allowed = NoticeWindow.Confirm(window, "允许匿名使用统计吗？",
                "开启后会报告本次升级成功、首次打开和后续安装、更新、启动方式与版本。"
                + "不含账号、设备名称或翻译内容。可在设置中关闭，不开启也能正常使用。",
                "允许统计", "不开启");
            _distribution?.ResolveUpgradeOffer(version, allowed);
        }
        if (_reallyExiting || _distribution is null) return;
        _distribution.WindowShown(version, _launchSource);
        _distributionTimer?.Start();
        _ = _distribution.FlushAsync(CancellationToken.None);
    }

    internal static void ReportVerifiedUpdate(string version)
    {
        if (Distribution is not { } statistics) return;
        statistics.UpdateVerified(version);
        _ = statistics.FlushAsync(CancellationToken.None);
    }

    private void DistributionTimer_Tick(object? sender, EventArgs e)
    {
        if (_distribution?.Enabled == true) _ = _distribution.FlushAsync(CancellationToken.None);
    }

    private void StopDistribution()
    {
        if (_distributionTimer is not null)
        {
            _distributionTimer.Stop();
            _distributionTimer.Tick -= DistributionTimer_Tick;
            _distributionTimer = null;
        }
        _distribution?.Dispose();
        _distribution = null;
    }
}
