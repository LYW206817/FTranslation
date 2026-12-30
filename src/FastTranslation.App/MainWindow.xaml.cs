using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using FastTranslation.App.Pages;
using FastTranslation.Core;
using FastTranslation.Core.Account;
using FastTranslation.Core.Documents;
using FastTranslation.Core.Notes;
using FastTranslation.Platform.Windows;

namespace FastTranslation.App;

/// <summary>
/// 主窗口负责导航、页面缓存和外观。收起侧栏不离开当前页。
/// </summary>
public partial class MainWindow : Window
{
    private readonly TranslationService _translation;
    private readonly WindowsReadAloud? _readAloud;
    private readonly AccountCoordinator _account;
    private readonly Func<AppSettings> _settings;
    private readonly SettingsService _settingsService;
    private readonly ISecretStore _secrets;
    private readonly HotkeyService _hotkey;
    private readonly HotkeyService _imageHotkey;
    private readonly Func<Task>? _checkUpdates;
    private readonly Action<bool> _setCaptureEnabled;
    private readonly Func<bool> _isCaptureEnabled;
    private readonly DocumentCoordinatorFactory _documents;

    private MainPageId _current = MainPageId.Home;
    private UserControl? _activePage;
    private bool _suppressCaptureToggle;
    private bool _ready;
    private bool _loginLocked;
    private int _themeTransitionVersion;

    public bool IsLoginLocked => _loginLocked;

    /// <summary>从首页转发过来，这样 App 不必伸手去拿某个页面实例。</summary>
    public event Action? SettingsRequested;

    /// <summary>截图取词归 App 所有；首页只是发起请求。</summary>
    public event Action? ScreenshotRequested;

    /// <summary>语音会话的额度预检、采集与浮窗都在 App 组装，页面只发起请求（与截图同分工）。</summary>
    public event Action? SpeechRequested;

    public MainWindow(
        TranslationService translation,
        AccountCoordinator account,
        Func<AppSettings> settings,
        SettingsService settingsService,
        ISecretStore secrets,
        HotkeyService hotkey,
        HotkeyService imageHotkey,
        DocumentCoordinatorFactory documents,
        Action<bool> setCaptureEnabled,
        Func<bool> isCaptureEnabled,
        Func<Task>? checkUpdates = null,
        WindowsReadAloud? readAloud = null)
    {
        InitializeComponent();
        App.ObserveFirstRender(this);
        WindowChrome.Apply(this);
        // WPF 首次居中可能把主屏的物理尺寸带到副屏。等句柄落屏后再按目标屏的 DPI 计算一次。
        var preferredSize = new Size(Width, Height);
        var minimumSize = new Size(MinWidth, MinHeight);
        _translation = translation;
        _readAloud = readAloud;
        _account = account;
        _settings = settings;
        _settingsService = settingsService;
        _secrets = secrets;
        _hotkey = hotkey;
        _imageHotkey = imageHotkey;
        _documents = documents;
        _checkUpdates = checkUpdates;
        _setCaptureEnabled = setCaptureEnabled;
        _isCaptureEnabled = isCaptureEnabled;

        // InitializeComponent 应用 IsChecked="True" 时就会触发 Checked，那时回调还不存在。
        // 所有会碰这些回调的代码都等这个标志。
        _ready = true;
        ApplyRail();
        RefreshTitlePalette();
        Sidebar.SizeChanged += (_, e) =>
        {
            if (e.WidthChanged) SyncRailDetails(e.NewSize.Width);
            if (e.HeightChanged) FitRail(e.NewSize.Height);
        };
        ApplyCaptureState();
        var profile = _account.Session?.Profile;
        RefreshAccountStatus(profile?.Email, profile?.PlanDisplay);
        ShowPage(MainPageId.Home);

        // v86/v186：页面在空闲时先建好并量一遍，但只在窗口可见之后才调度——
        // 未登录期间主窗口未显示时，ActualWidth 为 0，提前跑会在 ApplicationIdle 上空转重试。
        Loaded += (_, _) =>
        {
            SyncWindowChromeState();
            SchedulePrebuild();
        };
        SourceInitialized += (_, _) =>
        {
            if (WindowStartupLocation == WindowStartupLocation.CenterScreen && WindowState == WindowState.Normal)
                MonitorWorkArea.CenterOnWorkArea(this, preferredSize, margin: 12);
            SyncWindowChromeState();
        };
        StateChanged += (_, _) => SyncWindowChromeState();
        SizeChanged += (_, _) =>
        {
            if (WindowState == WindowState.Maximized) SyncWindowChromeState();
        };
        DpiChanged += (_, _) => Dispatcher.InvokeAsync(() => FitNewMonitor(minimumSize));
        IsVisibleChanged += (_, e) =>
        {
            if (e.NewValue is true)
            {
                SyncWindowChromeState();
                SchedulePrebuild();
            }
        };
    }

    private void FitNewMonitor(Size minimum)
    {
        if (!IsVisible) return;
        var work = MonitorWorkArea.ForWindow(this);
        MinWidth = Math.Min(minimum.Width, work.Width);
        MinHeight = Math.Min(minimum.Height, work.Height);
        if (WindowState == WindowState.Normal && (ActualWidth > work.Width || ActualHeight > work.Height))
            MonitorWorkArea.CenterOnWorkArea(this, new(Math.Max(ActualWidth, MinWidth), Math.Max(ActualHeight, MinHeight)), 0);
        SyncWindowChromeState();
    }

    private void PageViewport_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        // 小于常规最小窗口的工作区仍需容纳整个页面，标题栏保持系统尺寸与命中区域。
        var scale = Math.Min(e.NewSize.Width / 762, e.NewSize.Height / 562);
        PageHost.LayoutTransform = scale is > 0 and < 1 ? new ScaleTransform(scale, scale) : Transform.Identity;
    }

    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void Maximize_Click(object sender, RoutedEventArgs e) => ToggleMaximize();

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void BrandHeader_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            ToggleMaximize();
            return;
        }
        // 品牌区下半截超出 46 DIP CaptionHeight 时仍允许普通状态下按住拖拽窗口
        if (e.LeftButton == MouseButtonState.Pressed && WindowState != WindowState.Maximized)
        {
            try { DragMove(); }
            catch (InvalidOperationException) { /* 快速松键时 DragMove 可能抛出，忽略即可 */ }
        }
    }

    private void ToggleMaximize() =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    /// <summary>同步最大化/还原图标、无障碍标签，以及最大化时四边非客户区内缩。</summary>
    private void SyncWindowChromeState()
    {
        var maximized = WindowState == WindowState.Maximized;
        MaximizeGlyph.Visibility = maximized ? Visibility.Collapsed : Visibility.Visible;
        RestoreGlyph.Visibility = maximized ? Visibility.Visible : Visibility.Collapsed;
        var action = maximized ? "还原" : "最大化";
        MaximizeButton.ToolTip = action;
        AutomationProperties.SetName(MaximizeButton, action);

        var padding = WindowChrome.GetMaximizedPadding(this);
        if (!WindowChromeRoot.Margin.Equals(padding)) WindowChromeRoot.Margin = padding;
    }

    /// <summary>
    /// v185：登录墙。未登录时侧栏只留「账号」可点、取词开关禁用，并强制停在账号页；
    /// 登录成功后解锁并回到首页，登出后再次锁回账号页。重复调用是幂等的。
    /// </summary>
    public void SetLoginLocked(bool locked)
    {
        if (_loginLocked == locked) return;
        _loginLocked = locked;
        foreach (var button in SidebarItems.Children.OfType<Button>())
        {
            var isAccount = Enum.TryParse<MainPageId>(button.Tag as string, ignoreCase: true, out var id)
                && id == MainPageId.Account;
            button.IsEnabled = !locked || isAccount;
        }
        AccountSettings.IsEnabled = CaptureToggle.IsEnabled = !locked;
        if (locked) ShowPage(MainPageId.Account);
        else if (_current == MainPageId.Account) ShowPage(MainPageId.Home);
    }

    /// <summary>
    /// 侧边栏上今天等待复习的卡片数。尽力而为：未登录或离线就不显示角标，复习窗口自己会
    /// 说明原因。绝不在 <see cref="ShowPage"/> 里 await：切页面不能等网络。
    /// </summary>
    public async Task RefreshReviewBadgeAsync()
    {
        var generation = _account.SessionGeneration;
        if (_account.Session is null)
        {
            SetBadge(ReviewBadge, ReviewBadgeText, 0);
            return;
        }

        AccountApiResult<ReviewQueue> result;
        try
        {
            var dayStart = ReviewSchedule.StartOfLocalDay(DateTimeOffset.Now);
            result = await _account.ReviewQueueAsync(dayStart, 20, 50, CancellationToken.None);
        }
        catch (Exception)
        {
            // 角标只是装饰；这里的异常不能逃到 Dispatcher 上
            return;
        }

        if (generation != _account.SessionGeneration) return;
        SetBadge(ReviewBadge, ReviewBadgeText, result.Succeeded ? result.Value!.Count : 0);
    }

    private static void SetBadge(Border badge, TextBlock text, int count)
    {
        badge.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        text.Text = count > 99 ? "99+" : count.ToString();
    }

    internal (string? Theme, string? Accent) ActiveAppearanceSettings(AppSettings saved) =>
        CachedSettings is { IsVisible: true } settings
            ? (settings.PreviewThemeSetting, settings.PreviewAccentSetting)
            : (saved.Theme, saved.Accent);

    internal void RefreshSettingsAppearance()
    {
        RefreshTitlePalette();
        CachedSettings?.RefreshAccentChips();
    }

    /// <summary>
    /// 用当前窗体视觉树截一张同 DPI 快照覆盖在顶层做 220ms 交叉淡出，同时在底层立即换色，
    /// 消除切换系统主题或强调色时的整屏硬跳变；窗口隐藏、最小化或软件渲染时不额外做重绘动画。
    /// </summary>
    internal void RunThemeTransition(Action applyTheme)
    {
        if (!IsVisible
            || WindowState == WindowState.Minimized
            || RenderOptions.ProcessRenderMode == System.Windows.Interop.RenderMode.SoftwareOnly
            || TransitionHost.ActualWidth < 1
            || TransitionHost.ActualHeight < 1)
        {
            applyTheme();
            return;
        }

        var snapshot = CaptureThemeSnapshot();
        var version = ++_themeTransitionVersion;
        ThemeTransitionOverlay.BeginAnimation(OpacityProperty, null);
        ThemeTransitionOverlay.Source = snapshot;
        ThemeTransitionOverlay.Opacity = 1;
        ThemeTransitionOverlay.Visibility = Visibility.Visible;

        try
        {
            applyTheme();
        }
        catch
        {
            // 若换色中途失败，不能把旧截图蒙版永久留在窗口最上层挡住交互
            ClearThemeOverlay();
            throw;
        }

        var fade = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(220))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        fade.Completed += (_, _) =>
        {
            if (version != _themeTransitionVersion) return;
            ClearThemeOverlay();
        };
        ThemeTransitionOverlay.BeginAnimation(OpacityProperty, fade);
    }

    private RenderTargetBitmap CaptureThemeSnapshot()
    {
        var dpi = VisualTreeHelper.GetDpi(this);
        var pixelWidth = Math.Max(1, (int)Math.Round(TransitionHost.ActualWidth * dpi.DpiScaleX));
        var pixelHeight = Math.Max(1, (int)Math.Round(TransitionHost.ActualHeight * dpi.DpiScaleY));
        var snapshot = new RenderTargetBitmap(
            pixelWidth, pixelHeight, dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        // 渲染 TransitionHost 本身：若上一轮淡出仍在进行，会把此刻混合中的画面直接接过来。
        snapshot.Render(TransitionHost);
        snapshot.Freeze();
        return snapshot;
    }

    private void ClearThemeOverlay()
    {
        ThemeTransitionOverlay.BeginAnimation(OpacityProperty, null);
        ThemeTransitionOverlay.Source = null;
        ThemeTransitionOverlay.Visibility = Visibility.Collapsed;
    }

    /// <summary>切换到指定页面；同一个页面重复调用只刷新内容，不重建控件。</summary>
    public void ShowPage(MainPageId page)
    {
        // v185：登录墙。未登录时任何入口（侧栏、托盘、页面事件）都只能落到账号页，
        // 这样即便某个入口的按钮忘了禁用，也绕不过去。退出托盘不受影响。
        if (_loginLocked && page != MainPageId.Account) page = MainPageId.Account;

        // 重建同一个页面会丢掉里面已经输入的内容，所以缓存页面只做刷新——而这次刷新
        // 同时也是首次访问的加载，这就是它在 Build 之后也跑的原因：刚构造出来的页面
        // 还从没读过任何东西。
        if (_current == page && _activePage is not null)
        {
            RefreshPage(_activePage);
            return;
        }

        var previous = _activePage;
        _current = page;
        var next = Build(page);
        if (next.Parent is null)
        {
            next.Visibility = Visibility.Collapsed;
            PageHost.Children.Add(next);
        }

        // 先隐藏旧页再亮新页，让离开设置页的外观预览回退在目标页展示前完成。
        if (previous is not null && !ReferenceEquals(previous, next))
        {
            previous.Visibility = Visibility.Collapsed;
        }
        next.Visibility = Visibility.Visible;
        _activePage = next;

        SyncSidebar();
        RefreshPage(next);
    }

    private void SyncSidebar()
    {
        foreach (var button in SidebarItems.Children.OfType<Button>())
        {
            var active = Enum.TryParse<MainPageId>(button.Tag as string, true, out var id) && id == _current;
            SidebarState.SetIsActive(button, active);
        }
    }

    private async void Nav_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag }) return;
        if (!Enum.TryParse<MainPageId>(tag, ignoreCase: true, out var page)) return;
        var repeatSpeech = _current == page && page is MainPageId.Speech or MainPageId.SpeechHistory;
        ShowPage(page);
        // 首次进入由整页可见性事件请求，重复点击侧栏才在这里补一次。
        if (repeatSpeech && !_speechTargetLocked && !_loginLocked) await _account.UsageRefresh.RefreshAsync();
    }

    private void CaptureToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (!_ready || _suppressCaptureToggle) return;
        if (CaptureToggle.IsChecked is { } enabled)
        {
            SetCaptureLabel(enabled);
            _setCaptureEnabled(enabled);
        }
    }

    public void RefreshCaptureState()
    {
        if (_isCaptureEnabled() == (CaptureToggle.IsChecked == true)) return;
        ApplyCaptureState();
    }

    /// <summary>把开关的显示从状态写出，同时不让这次写入再回环到回调里。</summary>
    private void ApplyCaptureState()
    {
        var enabled = _isCaptureEnabled();
        _suppressCaptureToggle = true;
        try
        {
            CaptureToggle.IsChecked = enabled;
            SetCaptureLabel(enabled);
        }
        finally
        {
            _suppressCaptureToggle = false;
        }
    }
}
