using System.ComponentModel;
using System.Diagnostics;
using System.Net.Http;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using FastTranslation.Core;
using FastTranslation.Platform.Windows;
using Microsoft.Win32;

namespace FastTranslation.App;

/// <summary>只在已安装副本中为通过发布者验证的版本提供原地更新。</summary>
public partial class UpdateWindow : Window
{
    private const double BytesPerMb = 1024 * 1024;
    private readonly UpdateManifest _manifest;
    private readonly bool _canInstallInApp;
    private readonly DispatcherTimer _meter = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private readonly Stopwatch _sample = new();
    private CancellationTokenSource? _download;
    private string? _verifiedPath;
    private double _fraction;
    private bool _retryingWholeFile;
    private double _previousMb;

    public UpdateWindow(UpdateManifest manifest, ReleaseVersion currentVersion, bool selfInstallable)
    {
        InitializeComponent();
        _manifest = manifest;
        _canInstallInApp = selfInstallable;
        VersionText.Text = manifest.Version.ToString();
        ProductVersion.Text = $"Fast Translation {manifest.Version}";
        Subline.Text = $"当前版本 {currentVersion}" + (selfInstallable ? $"   ·   {manifest.SizeBytes / BytesPerMb:F1} MB" : "");
        NotesText.Text = selfInstallable && !string.IsNullOrWhiteSpace(manifest.Notes)
            ? manifest.Notes : "版本说明请查看官方下载页。";
        StatusText.Text = selfInstallable ? "应用会在安装时关闭，完成后自动打开。" : "请从官方下载页获取新版本。";
        if (!selfInstallable)
        {
            ApplyButton.Content = "打开下载页";
            LaterButton.Content = "关闭";
        }
        _meter.Tick += Meter_Tick;
        Loaded += Window_Loaded;
        Closed += Window_Closed;
    }

    /// <summary>仅在校验完成且用户未取消时交给更新协调器。</summary>
    public string? DownloadedPath { get; private set; }

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        SystemEvents.UserPreferenceChanged += System_UserPreferenceChanged;
        ApplySystemColors();
        ApplyButton.Focus();
    }

    private void Window_Closed(object? sender, EventArgs e)
    {
        SystemEvents.UserPreferenceChanged -= System_UserPreferenceChanged;
        _meter.Stop();
        _download?.Cancel();
        _download = null;
    }

    private void System_UserPreferenceChanged(object? sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category is UserPreferenceCategory.General or UserPreferenceCategory.Color or UserPreferenceCategory.VisualStyle)
            Dispatcher.InvokeAsync(ApplySystemColors);
    }

    private async void Apply_Click(object sender, RoutedEventArgs e)
    {
        if (!_canInstallInApp)
        {
            OpenDownloadPage();
            return;
        }
        if (_download != null) return;

        using var source = new CancellationTokenSource();
        _download = source;
        BeginDownload();
        var progress = new Progress<double>(value =>
        {
            if (_download != source) return;
            if (value == 0 && _fraction > 0)
            {
                _retryingWholeFile = true;
                _previousMb = 0;
                _sample.Restart();
                ShowProgress(0, "连接中…");
            }
            _fraction = Math.Clamp(value, 0, 1);
        });

        // 每轮使用单独的连接池，不复用上一次失败的连接。
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("FastTranslation-Updater");
        try
        {
            var result = await UpdateInstaller.DownloadAsync(http, _manifest, progress, source.Token);
            if (source.IsCancellationRequested) return;
            if (!result.Success || result.Path is not { Length: > 0 } path)
            {
                UpdateLog.Write($"download failed for {_manifest.Version}: {result.Detail}");
                ShowRetry();
                return;
            }

            UpdateLog.Write($"downloaded {_manifest.Version} -> {path} from {result.Detail}");
            App.ReportVerifiedUpdate(_manifest.Version.ToString());
            _verifiedPath = path;
            ShowProgress(1, "已就绪");
            if (Confirm.Visibility != Visibility.Visible) AcceptUpdate();
        }
        catch (OperationCanceledException) when (source.IsCancellationRequested) { }
        catch (Exception ex)
        {
            UpdateLog.Write($"download threw: {ex}");
            if (!source.IsCancellationRequested) ShowRetry();
        }
        finally
        {
            _meter.Stop();
            _download = null;
        }
    }

    private void BeginDownload()
    {
        Offer.Visibility = Visibility.Collapsed;
        Downloading.Visibility = Visibility.Visible;
        SetDialMode(true);
        CancelButton.Focus();
        _retryingWholeFile = false;
        _previousMb = _fraction = 0;
        ShowProgress(0, "连接中…");
        _sample.Restart();
        _meter.Start();
    }

    private void Meter_Tick(object? sender, EventArgs e)
    {
        double mb = _manifest.SizeBytes * _fraction / BytesPerMb;
        double delta = mb - _previousMb;
        double rate = Math.Max(0, delta) / Math.Max(0.001, _sample.Elapsed.TotalSeconds);
        _previousMb = mb;
        _sample.Restart();
        ShowProgress(_fraction, _fraction >= 1 ? "正在检查…" : $"{rate:F1} MB/s");
    }

    private void ShowProgress(double fraction, string speed)
    {
        Title = Headline.Text = fraction >= 1 ? "下载完成" :
            _retryingWholeFile ? "正在重新下载整包" : "正在下载更新";
        double size = _manifest.SizeBytes / BytesPerMb;
        Amount.Text = $"{size * fraction:F1} / {size:F1} MB";
        Speed.Text = speed;
        Percentage.Text = $"{(int)(fraction * 100)}%";
        DrawProgress(fraction);
    }

    private void ShowRetry()
    {
        HideConfirmation();
        SetDialMode(false);
        Downloading.Visibility = Visibility.Collapsed;
        Offer.Visibility = Visibility.Visible;
        Title = "更新未完成";
        StatusText.Text = "未能完成下载，请检查网络后重试。";
        ApplyButton.Content = "重新下载";
        ApplyButton.Focus();
    }

    private void AcceptUpdate()
    {
        DownloadedPath = _verifiedPath;
        DialogResult = true;
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (DownloadedPath != null || (_download == null && _verifiedPath == null)) return;
        e.Cancel = true;
        Page.IsEnabled = false;
        Confirm.Visibility = Visibility.Visible;
        KeepButton.Focus();
    }

    private void HideConfirmation()
    {
        Confirm.Visibility = Visibility.Collapsed;
        Page.IsEnabled = true;
    }

    private void Keep_Click(object sender, RoutedEventArgs e)
    {
        HideConfirmation();
        // 用户确认期间可能已经校验完成。明确继续后才允许关闭应用并交接安装。
        if (_verifiedPath != null) AcceptUpdate();
        else CancelButton.Focus();
    }

    private void Abandon_Click(object sender, RoutedEventArgs e)
    {
        _verifiedPath = null;
        _download?.Cancel();
        _download = null;
        Close();
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        if (Confirm.Visibility == Visibility.Visible) Keep_Click(sender, e);
        else Close();
    }

    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void Later_Click(object sender, RoutedEventArgs e) => Close();

    private void OpenDownloadPage()
    {
        var url = UpdateChannel.ReleasesPageUrl;
        try
        {
            Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            UpdateLog.Write($"open download page failed: {ex.Message}");
            StatusText.Text = $"打不开浏览器，请手动访问 {url}";
            return;
        }
        DialogResult = false;
    }
}
