using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using FastTranslation.App.Pages;
using FastTranslation.Core;
using FastTranslation.Core.Account;
using FastTranslation.Core.Documents;
using FastTranslation.Core.Notes;
using FastTranslation.Platform.Windows;
using FastTranslation.Providers.QwenMt;

namespace FastTranslation.App;

/// <summary>
/// 唯一的窗口（v48，设计 D13）：一个永不变化的侧边栏，加一个负责换内容的页面宿主。
/// 所有翻译工作都在 <see cref="MainPage"/> 里；这个类只是外壳。
/// </summary>
public partial class MainWindow : Window
{
    private readonly TranslationService _translation;
    private readonly AccountCoordinator _account;
    private readonly Func<AppSettings> _settings;
    private readonly SettingsService _settingsService;
    private readonly ISecretStore _secrets;
    private readonly HotkeyService _hotkey;
    private readonly Func<Task>? _checkUpdates;
    private readonly Action<bool> _setCaptureEnabled;
    private readonly Func<bool> _isCaptureEnabled;
    private readonly DocumentTranslationCoordinator _documents;

    private readonly Dictionary<MainPageId, UserControl> _pages = [];
    private readonly Dictionary<NoteKind, NotesPage> _shelves = [];
    private MainPage? _home;
    private AccountPage? _accountPage;
    private PlanPage? _plan;
    private SettingsPage? _settingsPage;
    private ReviewPage? _reviewPage;
    private DocumentPage? _documentPage;
    private SpeechPage? _speechPage;
    private bool _speechTargetLocked;
    private string? _speechState;
    private bool _speechStateIsError;

    // 额度提示由 App 取数后转发，页面自己不碰账号
    public void SetSpeechQuota(string text) => _speechPage?.SetQuota(text);

    /// <summary>工具条也可以先于语音页启动会话，懒加载时要补上锁定状态。</summary>
    public void SetSpeechTargetLocked(bool locked)
    {
        _speechTargetLocked = locked;
        _speechPage?.SetTargetLocked(locked);
    }

    /// <summary>
    /// 语音会话状态由 App 推进来。页面是懒构造的：会话可能在用户还没打开语音页时
    /// 就结束，所以这里必须记住最后一帧，等页面构造时补上。
    /// </summary>
    public void SetSpeechState(string text, bool isError)
    {
        _speechState = text;
        _speechStateIsError = isError;
        _speechPage?.SetState(text, isError);
    }
    private MainPageId _current = MainPageId.Home;
    private UserControl? _activePage;
    private bool _suppressCaptureToggle;
    private bool _ready;
    private bool _loginLocked;
    private bool _prebuildScheduled;
    private bool _prebuildDone;
    private int _themeTransitionVersion;

    public bool IsLoginLocked => _loginLocked;

    /// <summary>从首页转发过来，这样 App 不必伸手去拿某个页面实例。</summary>
    public event Action? SettingsRequested;

    /// <summary>截图取词归 App 所有；首页只是发起请求。</summary>
    public event Action? ScreenshotRequested;

    /// <summary>语音会话的额度预检、采集与浮窗都在 App 组装，页面只发起请求（与截图同分工）。</summary>
    public event Action? SpeechRequested;

    /// <summary>App 的 FT_UITEST 钩子会读首页的控件；Build() 保证在显示前已就绪。</summary>
    public MainPage PageHome => Build(MainPageId.Home) as MainPage ?? throw new InvalidOperationException("Home is a MainPage.");

    public MainWindow(
        TranslationService translation,
        AccountCoordinator account,
        Func<AppSettings> settings,
        SettingsService settingsService,
        ISecretStore secrets,
        HotkeyService hotkey,
        DocumentTranslationCoordinator documents,
        Action<bool> setCaptureEnabled,
        Func<bool> isCaptureEnabled,
        Func<Task>? checkUpdates = null)
    {
        InitializeComponent();
        WindowChrome.Apply(this);
        // v143：XAML 里的 1320x860 是按 1440x960 调的。1366x768 或 1920x1080@150%
        // 的笔记本工作区只有约 1280x672 DIP，窗口底部（侧栏开关、设置保存条）会直接落在屏幕外。
        // 启动时只缩不放：小屏适配到工作区，大屏保持设计尺寸。
        var work = SystemParameters.WorkArea;
        Width = Math.Min(Width, Math.Max(MinWidth, work.Width - 24));
        Height = Math.Min(Height, Math.Max(MinHeight, work.Height - 24));
        _translation = translation;
        _account = account;
        _settings = settings;
        _settingsService = settingsService;
        _secrets = secrets;
        _hotkey = hotkey;
        _documents = documents;
        _checkUpdates = checkUpdates;
        _setCaptureEnabled = setCaptureEnabled;
        _isCaptureEnabled = isCaptureEnabled;

        // InitializeComponent 应用 IsChecked="True" 时就会触发 Checked，那时回调还不存在。
        // 所有会碰这些回调的代码都等这个标志。
        _ready = true;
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
        SourceInitialized += (_, _) => SyncWindowChromeState();
        StateChanged += (_, _) => SyncWindowChromeState();
        SizeChanged += (_, _) =>
        {
            if (WindowState == WindowState.Maximized) SyncWindowChromeState();
        };
        DpiChanged += (_, _) => SyncWindowChromeState();
        IsVisibleChanged += (_, e) =>
        {
            if (e.NewValue is true)
            {
                SyncWindowChromeState();
                SchedulePrebuild();
            }
        };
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
        // 品牌区下半截超出 48 DIP CaptionHeight 时仍允许普通状态下按住拖拽窗口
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

    private void SchedulePrebuild()
    {
        if (_prebuildDone || _prebuildScheduled || !IsVisible) return;
        _prebuildScheduled = true;
        Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, PrebuildPages);
    }

    /// <summary>
    /// 把所有还没被打开过的页面构造出来并量一遍。控件模板的实例化与首次排版是切页开销的
    /// 大头，而它们和用户点哪一项无关——先付掉，点击时就只剩换 Content。
    /// 一次跑完，但放在窗口排好版之后的那一个空闲时刻；分成多次空闲时刻反而更糟——
    /// 用户一点侧栏，新的空闲任务就排到预热后面，越点越晚。
    /// </summary>
    private void PrebuildPages()
    {
        _prebuildScheduled = false;
        if (_prebuildDone || !IsVisible) return;
        var size = new Size(PageHost.ActualWidth, PageHost.ActualHeight);
        if (size.Width < 1 || size.Height < 1)
        {
            // 窗口还没排出尺寸：这次收工就再没机会预热了，等下一帧重试。
            SchedulePrebuild();
            return;
        }

        foreach (var id in Enum.GetValues<MainPageId>())
        {
            if (id == _current) continue;
            var page = Build(id);
            if (page.Parent is not null) continue;
            // Collapsed 元素会跳过 Measure，先量一遍预热模板再以隐藏态挂进 PageHost。
            page.Measure(size);
            page.Arrange(new Rect(size));
            page.Visibility = Visibility.Collapsed;
            PageHost.Children.Add(page);
        }
        _prebuildDone = true;
    }

    /// <summary>显示在侧边栏底部，这样不打开任何界面也能看到登录状态。</summary>
    public void RefreshAccountStatus(string? email, string? planDisplay)
    {
        // v143：这里只放邮箱。套餐名已经显示在「套餐」那一行的 PlanLabel 上，重复一遍
        // 会把 200px 宽的侧栏挤到截断（全角括号比半角更宽，长邮箱直接变成「（Lit…」）。
        AccountStatus.Text = email is null ? "账号：未登录" : "账号：" + email;
        PlanLabel.Text = email is null || string.IsNullOrEmpty(planDisplay) ? string.Empty : planDisplay;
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
        CaptureToggle.IsEnabled = !locked;
        if (locked) ShowPage(MainPageId.Account);
        else if (_current == MainPageId.Account) ShowPage(MainPageId.Home);
    }

    /// <summary>
    /// 侧边栏上今天等待复习的卡片数。尽力而为：未登录或离线就不显示角标，复习窗口自己会
    /// 说明原因。绝不在 <see cref="ShowPage"/> 里 await：切页面不能等网络。
    /// </summary>
    public async Task RefreshReviewBadgeAsync()
    {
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

        SetBadge(ReviewBadge, ReviewBadgeText, result.Succeeded ? result.Value!.Count : 0);
    }

    private static void SetBadge(Border badge, TextBlock text, int count)
    {
        badge.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        text.Text = count > 99 ? "99+" : count.ToString();
    }

    /// <summary>
    /// 页面按需构建并缓存：光设置页就拉进五组控件，而大多数会话根本不会打开它（设计 D13）。
    /// </summary>
    private UserControl Build(MainPageId page)
    {
        if (_pages.TryGetValue(page, out var existing)) return existing;
        var built = CreatePage(page);
        _pages[page] = built;
        return built;
    }

    /// <summary>
    /// 页面对应表的唯一出处。<see cref="Build"/> 负责缓存，这里只负责"哪个 id 造什么"，
    /// 分成两个方法是因为 switch 的增长速度比缓存逻辑快得多（v72）。
    /// </summary>
    private UserControl CreatePage(MainPageId page) => page switch
    {
        MainPageId.Home => Home(),
        MainPageId.Word => Notes(NoteKind.Word),
        MainPageId.Phrase => Notes(NoteKind.Phrase),
        MainPageId.Sentence => Notes(NoteKind.Sentence),
        MainPageId.Review => Review(),
        MainPageId.Document => Document(),
        MainPageId.Speech => Speech(),
        MainPageId.Account => Account(),
        MainPageId.Plan => Plan(),
        MainPageId.Settings => Settings(),
        _ => Placeholder(page),
    };

    /// <summary>
    /// 三层书架是同一个页面换个过滤条件，所以按种类分别缓存：在 单词 → 短语 → 单词 之间
    /// 切换时，不能重建（并重新拉取）同一份列表。
    /// </summary>
    private NotesPage Notes(NoteKind kind)
    {
        if (_shelves.TryGetValue(kind, out var cached)) return cached;
        var page = new NotesPage(_account, kind);
        page.ReviewRequested += () => ShowPage(MainPageId.Review);
        _shelves[kind] = page;
        return page;
    }

    /// <summary>
    /// 复习现在是一个页面了（v52，设计 D16）：独立窗口让练习感觉像离开了应用。
    /// 页面在导航之间保留自己的会话，所以只构建一次并复用。
    /// </summary>
    private ReviewPage Review()
    {
        if (_reviewPage is not null) return _reviewPage;
        var page = new ReviewPage(_account);
        page.NotesRequested += () => ShowPage(MainPageId.Word);
        page.QueueSettled += () => _ = RefreshReviewBadgeAsync();
        _reviewPage = page;
        return page;
    }

    /// <summary>
    /// 文档翻译页（v72）：一次只跑一份文档，所以页面也是单例——切走再切回来时进度条与
    /// 未翻译清单都还在，用户不会因为点错了一下标签就丢掉跑到一半的作业。
    /// </summary>
    private DocumentPage Document()
    {
        if (_documentPage is not null) return _documentPage;
        _documentPage = new DocumentPage(_documents, _account, _settings, _settingsService);
        return _documentPage;
    }

    private SpeechPage Speech()
    {
        if (_speechPage is not null) return _speechPage;
        var page = new SpeechPage(_settings, _settingsService);
        page.SetTargetLocked(_speechTargetLocked);
        page.SpeechStartRequested += () => SpeechRequested?.Invoke();
        if (_speechState is not null) page.SetState(_speechState, _speechStateIsError);
        _speechPage = page;
        return page;
    }

    // v72: 文档作业的三个回调从 App 一路转到这里，再由页面落到控件上。转一层是为了让
    // App 不必知道页面是否已经构造过——窗口藏在托盘里时作业照样能跑完，只是没人画它。
    public void PresentDocument(DocumentJobResult result) => _documentPage?.Present(result);

    /// <summary>登出时取消正在跑的文档作业；页面还没构造说明也没作业在跑。</summary>
    public void CancelDocumentRun() => _documentPage?.CancelRunning();

    public void ReportDocumentError(string message) => _documentPage?.ReportError(message);

    public void ReportDocumentProgress(double fraction, int done, int total) =>
        _documentPage?.ReportProgress(fraction, done, total);

    /// <summary>
    /// 没有匹配到的 id 会落到这里；上面每个 <see cref="MainPageId"/> 里的页面都有对应工厂。
    /// </summary>
    private UserControl Placeholder(MainPageId page)
    {
        var text = new TextBlock
        {
            Text = page + " (建设中)",
            FontSize = 14,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        text.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        var control = new UserControl { Content = text };
        control.SetResourceReference(Control.BackgroundProperty, "WindowBgBrush");
        return control;
    }

    internal (string? Theme, string? Accent) ActiveAppearanceSettings(AppSettings saved) =>
        _settingsPage is { IsVisible: true } settings
            ? (settings.PreviewThemeSetting, settings.PreviewAccentSetting)
            : (saved.Theme, saved.Accent);

    internal void RefreshSettingsAppearance() => _settingsPage?.RefreshAccentChips();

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

        var dpi = VisualTreeHelper.GetDpi(this);
        var pixelWidth = Math.Max(1, (int)Math.Round(TransitionHost.ActualWidth * dpi.DpiScaleX));
        var pixelHeight = Math.Max(1, (int)Math.Round(TransitionHost.ActualHeight * dpi.DpiScaleY));
        var snapshot = new RenderTargetBitmap(
            pixelWidth, pixelHeight, dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        // 渲染 TransitionHost 本身：若上一轮淡出仍在进行，会把此刻混合中的画面直接接过来。
        snapshot.Render(TransitionHost);
        snapshot.Freeze();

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
            ThemeTransitionOverlay.BeginAnimation(OpacityProperty, null);
            ThemeTransitionOverlay.Source = null;
            ThemeTransitionOverlay.Visibility = Visibility.Collapsed;
            throw;
        }

        var fade = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(220))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        fade.Completed += (_, _) =>
        {
            if (version != _themeTransitionVersion) return;
            ThemeTransitionOverlay.BeginAnimation(OpacityProperty, null);
            ThemeTransitionOverlay.Source = null;
            ThemeTransitionOverlay.Visibility = Visibility.Collapsed;
        };
        ThemeTransitionOverlay.BeginAnimation(OpacityProperty, fade);
    }

    private UserControl Home()
    {
        if (_home is not null) return _home;
        var page = new MainPage(_translation, _account, _settings, _settingsService, _secrets);
        page.SettingsRequested += () => SettingsRequested?.Invoke();
        page.ScreenshotRequested += () => ScreenshotRequested?.Invoke();
        page.PlanRequested += () => ShowPage(MainPageId.Plan);
        _home = page;
        return page;
    }

    /// <summary>
    /// 账号和套餐现在是两个页面：身份、名字和密码归账号，价格、计量和激活码归套餐。
    /// 两者之间的连接是一个事件，而不是共享实例。
    /// </summary>
    private AccountPage Account()
    {
        if (_accountPage is not null) return _accountPage;
        var page = new AccountPage(_account);
        page.PlanRequested += ShowPricing;
        _accountPage = page;
        return page;
    }

    private void ShowPricing()
    {
        ShowPage(MainPageId.Plan);
        if (_current == MainPageId.Plan && _activePage is PlanPage plan)
            plan.RevealPricing();
    }

    private PlanPage Plan()
    {
        if (_plan is not null) return _plan;
        _plan = new PlanPage(_account);
        return _plan;
    }

    private SettingsPage Settings()
    {
        if (_settingsPage is not null) return _settingsPage;
        _settingsPage = new SettingsPage(_settings(), _settingsService, _secrets, _hotkey, _checkUpdates);
        _settingsPage.Closed += () => ShowPage(MainPageId.Home);
        return _settingsPage;
    }

    /// <summary>切换到指定页面；同一个页面重复调用只刷新内容，不重建控件。</summary>
    /// <summary>QA 截图入口：把一条带词典的演示词条放进对应书架，不登录、不联网。</summary>
    internal void ShowNoteDemo(Note note)
    {
        var page = note.Kind switch
        {
            NoteKind.Word => MainPageId.Word,
            NoteKind.Phrase => MainPageId.Phrase,
            _ => MainPageId.Sentence,
        };
        if (Build(page) is NotesPage notes) notes.ShowDemo(note);
        ShowPage(page);
    }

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
            RefreshPage(page);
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
        RefreshPage(page);
    }

    /// <summary>
    /// 重新读取页面展示的来自设置/账号/服务端的内容。每次访问都会跑，包括刚刚构建出
    /// 页面的那一次。
    /// </summary>
    private void RefreshPage(MainPageId page)
    {
        switch (page)
        {
            case MainPageId.Account: _accountPage?.Reload(); break;
            case MainPageId.Plan: _plan?.Reload(); break;
            case MainPageId.Settings: _settingsPage?.ReloadFromSettings(); break;
            case MainPageId.Word: _shelves.GetValueOrDefault(NoteKind.Word)?.Reload(); break;
            case MainPageId.Phrase: _shelves.GetValueOrDefault(NoteKind.Phrase)?.Reload(); break;
            case MainPageId.Sentence: _shelves.GetValueOrDefault(NoteKind.Sentence)?.Reload(); break;
            // 进行中的练习要能在绕去书架再回来之后存活；只有选题模式会重新拉取
            case MainPageId.Review: _reviewPage?.Reload(); break;
            case MainPageId.Document: _documentPage?.Reload(); break;
            case MainPageId.Home: _home?.RefreshKeyStatus(); break;
        }
    }

    private void SyncSidebar()
    {
        foreach (var button in SidebarItems.Children.OfType<Button>())
        {
            var active = Enum.TryParse<MainPageId>(button.Tag as string, true, out var id) && id == _current;
            SidebarState.SetIsActive(button, active);
        }
    }

    private void Nav_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag }) return;
        if (!Enum.TryParse<MainPageId>(tag, ignoreCase: true, out var page)) return;
        ShowPage(page);
    }

    private void CaptureToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (!_ready || _suppressCaptureToggle) return;
        if (CaptureToggle.IsChecked is { } enabled)
        {
            CaptureToggle.Content = enabled ? "取词已开启" : "取词已暂停";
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
            CaptureToggle.Content = enabled ? "取词已开启" : "取词已暂停";
        }
        finally
        {
            _suppressCaptureToggle = false;
        }
    }
}
