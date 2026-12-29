using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using FastTranslation.Platform.Windows;

namespace FastTranslation.App;

public partial class MainWindow
{
    private bool _announcementChecked;
    private ReleaseNotesView? _announcement;
    private UpgradeAnnouncement? _pendingAnnouncement;

    protected override void OnContentRendered(EventArgs e)
    {
        // 登录窗也可能先显示。等主窗口及其首次确认对话框返回，不接管登录流程。
        base.OnContentRendered(e);
        if (_announcementChecked) return;
        _announcementChecked = true;
        if (!UpdateCoordinator.IsOfficialInstalledCopy()) return;

        var canInterrupt = IsVisible && WindowState != WindowState.Minimized && !_loginLocked
            && !_speechTargetLocked && _account.IsSignedIn && _announcement is null
            && !Environment.GetCommandLineArgs().Contains("--autostart", StringComparer.OrdinalIgnoreCase);
        var pending = UpgradeAnnouncement.TryPrepare(UpdateCoordinator.CurrentVersion, canInterrupt);
        if (pending is null) return;
        try
        {
            ShowAnnouncement(afterUpgrade: true);
            if (_announcement is not { IsUpgrade: true }) return;
            _pendingAnnouncement = pending;
            CompositionTarget.Rendering += Announcement_Rendering;
            pending = null;
        }
        finally { pending?.Dispose(); }
    }

    private void Announcement_Rendering(object? sender, EventArgs e)
    {
        // Rendering 在绘制前触发。等本帧渲染工作返回后，再确认仍是原来那张可见的居中公告。
        CompositionTarget.Rendering -= Announcement_Rendering;
        var view = _announcement;
        _ = Dispatcher.InvokeAsync(() =>
        {
            if (view is null || view != _announcement) return;
            using var pending = _pendingAnnouncement;
            _pendingAnnouncement = null;
            if (IsVisible && WindowState != WindowState.Minimized && view.IsUpgrade && view.IsLoaded
                && view.IsVisible && view.ActualWidth > 0 && view.ActualHeight > 0)
                pending?.ConfirmDisplayed();
        }, DispatcherPriority.Loaded);
    }

    private void AnnouncementButton_Click(object sender, RoutedEventArgs e)
    {
        if (_announcement is null) ShowAnnouncement(afterUpgrade: false);
        else CloseAnnouncement();
    }

    internal void ShowAnnouncement(bool afterUpgrade)
    {
        if (_announcement is not null || _loginLocked) return;
        var view = new ReleaseNotesView(afterUpgrade);
        _announcement = view;
        view.Dismissed += CloseAnnouncement;
        AnnouncementLayer.Children.Add(view);
        AnnouncementShade.Background = new SolidColorBrush(
            (Color)ColorConverter.ConvertFromString(ThemePalette.Light.TextPrimary));
        AnnouncementShade.Visibility = afterUpgrade ? Visibility.Visible : Visibility.Collapsed;
        AnnouncementLayer.Visibility = Visibility.Visible;
        AnnouncementLayer.SizeChanged += AnnouncementLayer_SizeChanged;
        PreviewKeyDown += MainWindow_AnnouncementKeyDown;
        PreviewMouseDown += MainWindow_AnnouncementMouseDown;
        IsVisibleChanged += MainWindow_AnnouncementVisibilityChanged;
        StateChanged += MainWindow_AnnouncementStateChanged;
        Deactivated += MainWindow_AnnouncementDeactivated;
        if (!afterUpgrade)
        {
            AnnouncementButton.SetResourceReference(ForegroundProperty, "BrandTextBrush");
            AnnouncementButton.SetResourceReference(BackgroundProperty, "BrandFillBrush");
        }
        PlaceAnnouncement();
        if (IsActive) view.FocusAction();
    }

    private void PlaceAnnouncement()
    {
        if (_announcement is not { } view || AnnouncementLayer.ActualWidth <= 0) return;
        var bell = AnnouncementButton.TranslatePoint(
            new Point(AnnouncementButton.ActualWidth / 2, AnnouncementButton.ActualHeight), AnnouncementLayer);
        view.Place(AnnouncementLayer.ActualWidth, bell);
    }

    private void AnnouncementLayer_SizeChanged(object sender, SizeChangedEventArgs e) => PlaceAnnouncement();

    private void MainWindow_AnnouncementKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        CloseAnnouncement();
    }

    private void MainWindow_AnnouncementMouseDown(object sender, MouseButtonEventArgs e)
    {
        // 下拉层不捕获鼠标，点页面时同一次点击仍交给原控件。
        if (_announcement is { IsUpgrade: false, IsMouseOver: false } && !AnnouncementButton.IsMouseOver)
            CloseAnnouncement(restoreFocus: false);
    }

    private void AnnouncementShade_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        CloseAnnouncement();
    }

    private void MainWindow_AnnouncementDeactivated(object? sender, EventArgs e)
    {
        if (_announcement is { IsUpgrade: false }) CloseAnnouncement(restoreFocus: false);
    }

    private void MainWindow_AnnouncementVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (!IsVisible) CloseAnnouncement(restoreFocus: false);
    }

    private void MainWindow_AnnouncementStateChanged(object? sender, EventArgs e)
    {
        if (WindowState == WindowState.Minimized) CloseAnnouncement(restoreFocus: false);
    }

    private void CloseAnnouncement() => CloseAnnouncement(restoreFocus: true);

    private void CloseAnnouncement(bool restoreFocus)
    {
        if (_announcement is not { } view) return;
        if (_pendingAnnouncement is not null)
        {
            CompositionTarget.Rendering -= Announcement_Rendering;
            _pendingAnnouncement.Dispose();
            _pendingAnnouncement = null;
        }
        _announcement = null;
        AnnouncementLayer.SizeChanged -= AnnouncementLayer_SizeChanged;
        PreviewKeyDown -= MainWindow_AnnouncementKeyDown;
        PreviewMouseDown -= MainWindow_AnnouncementMouseDown;
        IsVisibleChanged -= MainWindow_AnnouncementVisibilityChanged;
        StateChanged -= MainWindow_AnnouncementStateChanged;
        Deactivated -= MainWindow_AnnouncementDeactivated;
        view.Dismissed -= CloseAnnouncement;
        AnnouncementLayer.Visibility = Visibility.Collapsed;
        AnnouncementLayer.Children.Remove(view);
        AnnouncementButton.ClearValue(ForegroundProperty);
        AnnouncementButton.ClearValue(BackgroundProperty);
        if (restoreFocus && IsActive) AnnouncementButton.Focus();
    }
}
