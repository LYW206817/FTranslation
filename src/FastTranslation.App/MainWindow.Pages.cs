using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using FastTranslation.App.Pages;
using FastTranslation.App.Speech;
using FastTranslation.Core.Documents;
using FastTranslation.Core.Notes;
using FastTranslation.Core.Speech;
using FastTranslation.Platform.Windows;

namespace FastTranslation.App;

public partial class MainWindow
{
    // 页面 ID 已经区分三种书架。预构建和按需访问必须经过同一缓存，避免重复订阅和丢失编辑状态。
    private readonly Dictionary<MainPageId, UserControl> _pages = [];
    private bool _prebuildScheduled;
    private bool _prebuildDone;
    private bool _speechTargetLocked;
    private string? _speechState;
    private bool _speechStateIsError;
    private SpeechHistoryStore? _historySource;
    private SpeechWindow? _activeSpeechWindow;
    internal event Action? SpeechAppearanceChanged;
    internal event Action<CaptionSample?>? SpeechSizePreviewRequested;
    internal event Action? HistoryPreferenceChanged;
    private event Action? RecentRecordsInvalidated;
    private event Action? HistoryInvalidated;

    // 后台进度与外观通知只能更新已有控件，不得为了通知创建未访问的页面。
    private SpeechPage? CachedSpeech => _pages.GetValueOrDefault(MainPageId.Speech) as SpeechPage;
    private SpeechHistoryPage? CachedHistory => _pages.GetValueOrDefault(MainPageId.SpeechHistory) as SpeechHistoryPage;
    private DocumentPage? CachedDocument => _pages.GetValueOrDefault(MainPageId.Document) as DocumentPage;
    private SettingsPage? CachedSettings => _pages.GetValueOrDefault(MainPageId.Settings) as SettingsPage;

    /// <summary>FT_UITEST 探针与侧栏共用同一首页，即使探针在页面显示前读控件。</summary>
    public MainPage PageHome => (MainPage)Build(MainPageId.Home);

    internal void RefreshTargetLanguage(string previous)
    {
        if (_pages.GetValueOrDefault(MainPageId.Home) is MainPage home) home.RefreshTargetLanguage();
        CachedSettings?.RefreshTargetLanguage(previous);
    }

    /// <summary>工具条也可以先于语音页启动会话，懒加载时要补上锁定状态。</summary>
    public void SetSpeechTargetLocked(bool locked)
    {
        _speechTargetLocked = locked;
        CachedSpeech?.SetTargetLocked(locked);
        CachedHistory?.Launcher.SetTargetLocked(locked);
    }

    /// <summary>
    /// 语音会话状态由 App 推进来。页面是懒构造的：会话可能在用户还没打开语音页时
    /// 就结束，所以这里必须记住最后一帧，等页面构造时补上。
    /// </summary>
    public void SetSpeechState(string text, bool isError)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => SetSpeechState(text, isError));
            return;
        }
        _speechState = text;
        _speechStateIsError = isError;
        CachedSpeech?.SetState(text, isError);
        CachedHistory?.Launcher.SetState(text, isError);
    }

    // v72: 文档作业的三个回调从 App 一路转到这里，再由页面落到控件上。转一层是为了让
    // App 不必知道页面是否已经构造过——窗口藏在托盘里时作业照样能跑完，只是没人画它。
    public void PresentDocument(DocumentJobResult result) => CachedDocument?.Present(result);

    /// <summary>登出时取消正在跑的文档作业；页面还没构造说明也没作业在跑。</summary>
    public void CancelDocumentRun() => CachedDocument?.CancelRunning();

    public void ReportDocumentError(string message) => CachedDocument?.ReportError(message);

    public void ReportDocumentProgress(double fraction, int done, int total) =>
        CachedDocument?.ReportProgress(fraction, done, total);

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
        MainPageId.Home => CreateHome(),
        MainPageId.Word => CreateNotes(NoteKind.Word),
        MainPageId.Phrase => CreateNotes(NoteKind.Phrase),
        MainPageId.Sentence => CreateNotes(NoteKind.Sentence),
        MainPageId.Review => CreateReview(),
        MainPageId.Document => new DocumentPage(_documents, _account, _settings, _settingsService),
        MainPageId.Speech => CreateSpeech(),
        MainPageId.SpeechHistory => CreateHistory(),
        MainPageId.Account => CreateAccount(),
        MainPageId.Plan => new PlanPage(_account),
        MainPageId.Settings => CreateSettings(),
        _ => Placeholder(page),
    };

    private MainPage CreateHome()
    {
        var page = new MainPage(_translation, _account, _settings, _settingsService, _secrets, _readAloud);
        BindRecent(page.Recent);
        page.HistoryShortcut.Click += (_, _) => OpenHistory(null);
        page.SpeechShortcut.Click += (_, _) => ShowPage(MainPageId.Speech);
        page.SettingsRequested += () => SettingsRequested?.Invoke();
        page.ScreenshotRequested += () => ScreenshotRequested?.Invoke();
        page.PlanRequested += () => ShowPage(MainPageId.Plan);
        return page;
    }

    private NotesPage CreateNotes(NoteKind kind)
    {
        var page = new NotesPage(_account, kind);
        page.ReviewRequested += () => ShowPage(MainPageId.Review);
        return page;
    }

    /// <summary>
    /// 复习现在是一个页面了（v52，设计 D16）：独立窗口让练习感觉像离开了应用。
    /// 页面在导航之间保留自己的会话，所以只构建一次并复用。
    /// </summary>
    private ReviewPage CreateReview()
    {
        var page = new ReviewPage(_account);
        page.NotesRequested += () => ShowPage(MainPageId.Word);
        page.QueueSettled += () => _ = RefreshReviewBadgeAsync();
        return page;
    }

    private SpeechPage CreateSpeech()
    {
        var page = new SpeechPage(_settings, _settingsService, _account);
        BindRecent(page.Recent);
        page.AppearanceChanged += () => SpeechAppearanceChanged?.Invoke();
        page.SizePreviewRequested += sample => SpeechSizePreviewRequested?.Invoke(sample);
        page.HistoryPreferenceChanged += () => HistoryPreferenceChanged?.Invoke();
        page.SetTargetLocked(_speechTargetLocked);
        page.Launcher.SetSession(_activeSpeechWindow);
        page.Sample.SetSession(_activeSpeechWindow);
        page.SpeechStartRequested += () => SpeechRequested?.Invoke();
        if (_speechState is not null) page.SetState(_speechState, _speechStateIsError);
        return page;
    }

    private SpeechHistoryPage CreateHistory()
    {
        var page = new SpeechHistoryPage(_settings, _settingsService, _account);
        page.SpeechRequested += () => SpeechRequested?.Invoke();
        page.BackRequested += () => ShowPage(MainPageId.Speech);
        page.RecordsChanged += () => RecentRecordsInvalidated?.Invoke();
        page.Launcher.SetTargetLocked(_speechTargetLocked);
        page.Launcher.SetSession(_activeSpeechWindow);
        if (_speechState is not null) page.Launcher.SetState(_speechState, _speechStateIsError);
        page.UseSource(_historySource);
        HistoryInvalidated += async () =>
        {
            page.UseSource(_historySource);
            await page.RefreshAsync();
        };
        return page;
    }

    private void BindRecent(RecentSpeechRecords recent)
    {
        recent.OpenRequested += OpenHistory;
        recent.UseSource(_historySource, _settings().IsSpeechHistoryEnabled);
        RecentRecordsInvalidated += async () =>
        {
            recent.UseSource(_historySource, _settings().IsSpeechHistoryEnabled);
            if (recent.IsVisible) await recent.RefreshAsync();
        };
    }

    private void OpenHistory(SpeechRecordSummary? summary)
    {
        if (!_loginLocked) ((SpeechHistoryPage)Build(MainPageId.SpeechHistory)).Prepare(summary);
        ShowPage(MainPageId.SpeechHistory);
    }

    internal void RefreshSpeechAppearance() => CachedSpeech?.RefreshAppearance();

    /// <summary>连接建立后让两个页面控制同一浮窗；结束或关闭时传空，释放镜像。</summary>
    public void SetSpeechSession(SpeechWindow? window)
    {
        _activeSpeechWindow = window;
        CachedSpeech?.Launcher.SetSession(window);
        CachedSpeech?.Sample.SetSession(window);
        CachedHistory?.Launcher.SetSession(window);
    }

    /// <summary>绑定当前登录会话的本机记录源。退出时传空，立即清除所有缓存页上的旧账号文本。</summary>
    public void UseSpeechHistory(SpeechHistoryStore? store)
    {
        _historySource = store;
        RefreshSpeechHistory();
    }

    internal void RefreshSpeechHistory()
    {
        RecentRecordsInvalidated?.Invoke();
        HistoryInvalidated?.Invoke();
    }

    /// <summary>
    /// 账号和套餐现在是两个页面：身份、名字和密码归账号，价格、计量和激活码归套餐。
    /// 两者之间的连接是一个事件，而不是共享实例。
    /// </summary>
    private AccountPage CreateAccount()
    {
        var page = new AccountPage(_account);
        page.PlanRequested += ShowPricing;
        return page;
    }

    private void ShowPricing()
    {
        ShowPage(MainPageId.Plan);
        if (_current == MainPageId.Plan && _activePage is PlanPage plan)
            plan.RevealPricing();
    }

    private SettingsPage CreateSettings()
    {
        var page = new SettingsPage(_settings(), _settingsService, _secrets, _hotkey, _checkUpdates);
        page.Closed += () => ShowPage(MainPageId.Home);
        return page;
    }

    /// <summary>
    /// 没有匹配到的 id 会落到这里；上面每个 <see cref="MainPageId"/> 里的页面都有对应工厂。
    /// </summary>
    private static UserControl Placeholder(MainPageId page)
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

    // 切换和重复点击都刷新当前实例。复习页自己判断是否正在练习，不在这里重建队列。
    private static void RefreshPage(UserControl page)
    {
        switch (page)
        {
            case AccountPage account: account.Reload(); break;
            case PlanPage plan: plan.Reload(); break;
            case SpeechPage speech: speech.Reload(); break;
            case SpeechHistoryPage history: history.Launcher.Reload(); break;
            case SettingsPage settings: settings.ReloadFromSettings(); break;
            case NotesPage notes: notes.Reload(); break;
            case ReviewPage review: review.Reload(); break;
            case DocumentPage document: document.Reload(); break;
            case MainPage home:
                home.RefreshTargetLanguage();
                home.RefreshKeyStatus();
                break;
        }
    }
}
