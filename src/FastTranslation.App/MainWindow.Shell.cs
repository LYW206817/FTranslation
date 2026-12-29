using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using FastTranslation.Platform.Windows;

namespace FastTranslation.App;

public partial class MainWindow
{
    private const double ExpandedRailWidth = 198;
    private const double CompactRailWidth = 72;
    private const double RailTravel = ExpandedRailWidth - CompactRailWidth;
    private const double CollapseDurationMs = 200;
    private const double ExpandDurationMs = 230;

    private void SidebarToggle_Click(object sender, RoutedEventArgs e)
    {
        var settings = _settings();
        settings.IsSidebarCollapsed = !settings.IsSidebarCollapsed;
        if (!SaveShellPreferences())
        {
            settings.IsSidebarCollapsed = !settings.IsSidebarCollapsed;
            return;
        }
        ApplyRail(animate: true);
    }

    private void ApplyRail(bool animate = false)
    {
        var collapsed = _settings().IsSidebarCollapsed;
        var action = collapsed ? "展开侧栏" : "收起侧栏";
        SidebarToggle.ToolTip = action;
        AutomationProperties.SetName(SidebarToggle, action);
        foreach (var button in SidebarItems.Children.OfType<Button>())
            button.ToolTip = collapsed ? AutomationProperties.GetName(button) : null;

        var target = collapsed ? CompactRailWidth : ExpandedRailWidth;
        var current = Sidebar.Width;
        var remaining = Math.Abs(target - current);
        // Width 的基值始终是最终布局。反向时从正在显示的宽度接手，上一轮没有延后执行的回调。
        Sidebar.Width = target;
        if (!animate || !IsVisible || !SystemParameters.ClientAreaAnimation || remaining < 0.5)
        {
            Sidebar.BeginAnimation(WidthProperty, null);
            SyncRailDetails(target);
            return;
        }

        var fullDuration = collapsed ? CollapseDurationMs : ExpandDurationMs;
        var duration = TimeSpan.FromMilliseconds(fullDuration * Math.Sqrt(remaining / RailTravel));
        Sidebar.BeginAnimation(WidthProperty, new DoubleAnimation(current, target, duration)
        {
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
            FillBehavior = FillBehavior.Stop,
        }, HandoffBehavior.SnapshotAndReplace);
    }

    private void SyncRailDetails(double width)
    {
        var progress = Math.Clamp((width - CompactRailWidth) / RailTravel, 0, 1);
        var opacity = FadeIn(progress, 0.54, 0.96);
        var showText = opacity == 0 ? Visibility.Collapsed : Visibility.Visible;
        SidebarState.SetLabelOpacity(this, opacity);
        ProfileText.Visibility = AccountSettings.Visibility = CaptureDescription.Visibility = showText;
        ProfileText.Opacity = AccountSettings.Opacity = CaptureDescription.Opacity = opacity;

        // 品牌名比导航文案宽，先退场，给右侧移动中的按钮留空间。
        Wordmark.Opacity = FadeIn(progress, 0.18, 0.54);
        Wordmark.Visibility = Wordmark.Opacity == 0 ? Visibility.Collapsed : Visibility.Visible;
        BrandName.Opacity = FadeIn(progress, 0.78, 1);
        // 收起后把 30 DIP 按钮居中到 47 DIP 的图标列，外框不翻转。
        ToggleOffset.X = (SidebarToggle.Width - 47) * 0.5 * (1 - progress);
        ToggleDirection.ScaleX = 2 * progress - 1;
    }

    private static double FadeIn(double value, double start, double end)
    {
        var t = Math.Clamp((value - start) / (end - start), 0, 1);
        return t * t * (3 - 2 * t);
    }

    private void SetCaptureLabel(bool enabled)
    {
        var label = enabled ? "取词已开启" : "取词已暂停";
        CaptureDescription.Text = label;
        CaptureToggle.ToolTip = label;
        AutomationProperties.SetName(CaptureToggle, label);
    }

    // 最小窗口也保留全部入口。极端字体/缩放下由外层 ScrollViewer 兜底。
    private void FitRail(double height)
    {
        var rowHeight = height < 690 ? 53d : height < 785 ? 64d : 78d;
        if (!rowHeight.Equals(Resources["RecentLineHeight"])) Resources["RecentLineHeight"] = rowHeight;
        var compact = height < 722;
        BrandHeader.Height = compact ? 56 : 80;
        var buttonHeight = Math.Clamp(Math.Floor((height - (compact ? 190 : 246)) / 11) - 4, 33, 43);
        foreach (var item in SidebarItems.Children.OfType<FrameworkElement>())
        {
            if (item is Button button) button.Height = buttonHeight;
            else if (item is Border divider) divider.Margin = new Thickness(11, compact ? 6 : 12, 11, compact ? 6 : 12);
        }
    }

    private void QuickAccent_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string accent }) ChangeShellAppearance(null, accent);
    }

    private void SchemeButton_Click(object sender, RoutedEventArgs e) =>
        ChangeShellAppearance(ThemePalette.Current == AppTheme.Dark ? ThemePalette.LightSetting : ThemePalette.DarkSetting, null);

    private void ChangeShellAppearance(string? theme, string? accent)
    {
        // 设置页有独立的保存/取消语义。顶栏与页面操作同一份预览，不提前提交用户的表单。
        if (CachedSettings is { IsVisible: true } page)
        {
            page.PreviewFromTitleBar(theme, accent);
        }
        else
        {
            var settings = _settings();
            var previous = (settings.Theme, settings.Accent);
            settings.Theme = theme ?? settings.Theme;
            settings.Accent = accent ?? settings.Accent;
            if (!SaveShellPreferences())
            {
                (settings.Theme, settings.Accent) = previous;
                return;
            }
            App.ApplyAppearance(settings.Theme, settings.Accent);
        }
        RefreshTitlePalette();
    }

    private bool SaveShellPreferences()
    {
        if (_settingsService.TrySave(_settings())) return true;
        ToastWindow.Show("无法保存界面设置，请检查本机存储空间和权限。");
        return false;
    }

    private void RefreshTitlePalette()
    {
        _announcement?.RefreshArtwork();
        foreach (var button in new[] { LakeAccent, BlueAccent, VioletAccent })
        {
            var accent = ThemePalette.ResolveAccent(button.Tag as string);
            var selected = ThemePalette.CurrentAccent == accent;
            button.Background = ThemeBridge.AccentSwatch(accent);
            SidebarState.SetIsActive(button, selected);
            AutomationProperties.SetItemStatus(button, selected ? "当前配色" : string.Empty);
        }
        var dark = ThemePalette.Current == AppTheme.Dark;
        SchemeIcon.Data = (Geometry)FindResource(dark ? "Outline.sun" : "Outline.moon");
        var label = dark ? "切换到浅色" : "切换到深色";
        SchemeButton.ToolTip = label;
        AutomationProperties.SetName(SchemeButton, label);
    }

    /// <summary>侧栏用邮箱前缀和套餐分行显示。完整账号只放在提示中。</summary>
    public void RefreshAccountStatus(string? email, string? planDisplay)
    {
        var name = email?.Split('@', 2)[0];
        var signedIn = !string.IsNullOrWhiteSpace(name);
        AccountStatus.Text = signedIn ? name! : "未登录";
        AvatarLetter.Text = signedIn ? StringInfo.GetNextTextElement(name!).ToUpperInvariant() : "FT";
        PlanLabel.Text = signedIn ? planDisplay ?? "" : "登录账号";
        AccountSummary.ToolTip = signedIn ? $"{email} · {PlanLabel.Text}" : "登录账号";
    }
}
