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
        if (Current is not App { _firstWindowShown: false } app) return;
        window.ContentRendered += app.Window_ContentRendered;
    }

    private void Window_ContentRendered(object? sender, EventArgs e)
    {
        if (sender is not Window window) return;
        window.ContentRendered -= Window_ContentRendered;
        if (_firstWindowShown || _reallyExiting) return;
        // 首帧回调排队期间可能已收回托盘。更新检查仍须结束，首次显示统计只认可见窗口。
        _updates?.FirstWindowRendered();
        if (!window.IsVisible) return;
        _firstWindowShown = true;
        if (_distribution is null) return;
        _distribution.WindowShown(UpdateCoordinator.CurrentVersion.ToString(), _launchSource);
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
