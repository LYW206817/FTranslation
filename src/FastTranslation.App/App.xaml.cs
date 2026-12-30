using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using FastTranslation.Core;
using FastTranslation.Platform.Windows;

namespace FastTranslation.App;

public partial class App : Application, IResultPresenter
{
    private const string SingleInstanceMutexName = "FastTranslation.SingleInstance";
    private const string ActivateEventName = "Local/FastTranslation.Activate";
    private static readonly TimeSpan ActivationPollInterval = TimeSpan.FromMilliseconds(500);

    private Mutex? _mutex;
    private volatile bool _reallyExiting;
    private TrayIconService? _tray;
    private readonly SettingsService _settingsService = new();
    private AppSettings _settings = new();
    private bool _appearanceApplied;
    private bool _systemEventsSubscribed;
    // v127: 第二次启动在读盘前就 Shutdown()，但 WPF 仍会触发 OnExit。没有这个标志时
    // OnExit 会把字段里的默认 AppSettings 写回 settings.json，用户的语言/热键/主题全丢。
    private bool _settingsLoaded;
    private readonly DpapiSecretStore _secrets = new();
    private UpdateCoordinator? _updates;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        if (SelectionReaderProcess.TryRun(e.Args) || !ElevationHandoff.CanStart(e.Args) || !TryStartSingleInstance())
        {
            Shutdown();
            return;
        }

        DispatcherUnhandledException += OnDispatcherException;
        LoadSettingsAndAppearance();
        var accountClient = InitializeAccount();
        _translation = CreateTranslationService();
        var captureStarted = TryInitializeSelection(_translation);
        RegisterSelectionHotkey();
        InitializeTray(captureStarted);
        InitializeScreenshots();
        RegisterToolHotkeys(_tray);

        _ = Task.Run(RunGatewayProbeLoopAsync);
        StartUpdatesAndPrewarm();
        if (TryOpenUiProbe()) return;
        InitializeDistribution(e.Args);

        // v186：未登录先弹独立登录/注册弹窗，不显示主界面；已登录直接进首页。
        _heartbeat = new AccountHeartbeat(_account, accountClient);
        _ = StartInitialAuthFlowAsync();
    }

    private bool TryStartSingleInstance()
    {
        bool isNew;
        try { _mutex = new Mutex(true, SingleInstanceMutexName, out isNew); }
        catch (UnauthorizedAccessException)
        {
            // 普通权限再次启动时可能无权打开已提升实例的互斥体，不能另开一套取词与设置。
            MessageBox.Show("已有较高权限的实例在运行，请从托盘打开或退出后再启动。", "Fast Translation");
            return false;
        }
        if (!isNew)
        {
            // 第二次启动：唤醒已存在实例的窗口，而不是静默退出
            try
            {
                using var activate = EventWaitHandle.OpenExisting(ActivateEventName);
                activate.Set();
            }
            catch (Exception ex)
            {
                // 第一实例可能仍在注册唤醒事件；通知失败也不能让第二实例接管设置。
                System.Diagnostics.Debug.WriteLine($"activate failed: {ex.GetType().Name}");
            }
            return false;
        }

        // 在主线程发布事件，让刚启动的第二实例能立即唤醒；由等待线程释放，避免在 WaitOne 中途关句柄。
        var activateEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ActivateEventName);
        var activateListener = new Thread(() =>
        {
            using (activateEvent)
            {
                while (!_reallyExiting)
                {
                    if (activateEvent.WaitOne(ActivationPollInterval)) Dispatcher.BeginInvoke(ShowMainWindow);
                }
            }
        })
        { IsBackground = true, Name = "FT.ActivateListener" };
        activateListener.Start();
        return true;
    }

    private static void OnDispatcherException(object sender, DispatcherUnhandledExceptionEventArgs args)
    {
        System.Diagnostics.Debug.WriteLine($"UI unhandled: {args.Exception}");
        if (Environment.GetEnvironmentVariable("FT_UITEST") is not null)
        {
            try { File.AppendAllText(Path.GetTempPath() + "ft-uitest-errors.log", $"{DateTime.Now:HH:mm:ss.fff} {args.Exception}\n"); }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"UI log: {ex.GetType().Name}"); }
        }
        args.Handled = true; // 托盘应用绝不能因为一个坏事件就静默死掉
    }

    private void LoadSettingsAndAppearance()
    {
        _settings = _settingsService.Load();
        _settingsLoaded = !_settingsService.HasLoadError;

        // v115：低内存模式默认关闭，优先 GPU 流畅度。软件渲染能把空闲私有工作集从
        // 约 150MB 降到约 61MB，但整窗重绘会明显卡顿，只留给愿意用流畅度换内存的人。
        // 必须在任何 Window 创建之前设置，设置页里的改动下次启动生效。
        // SoftwareRendering=false 走 Default（通常 GPU），true 强制 SoftwareOnly。
        System.Windows.Media.RenderOptions.ProcessRenderMode = _settings.SoftwareRendering
            ? System.Windows.Interop.RenderMode.SoftwareOnly
            : System.Windows.Interop.RenderMode.Default;

        // 调色板要在任何窗口存在之前就位：XAML 画刷是冻结替换的，
        // ThemeBridge 写入后每个样式和模板都能拿到当前主题（v24/v89）
        ApplyAppearance(_settings.Theme, _settings.Accent);

        // v148：系统深浅色切换后若当前仍选「跟随系统」（含设置页未保存预览态），
        // 同步重刷界面、浮层与原生标题栏，不再必须重启才跟上系统配色。
        Microsoft.Win32.SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
        _systemEventsSubscribed = true;
    }

    [MemberNotNull(nameof(_tray))]
    private void InitializeTray(bool captureStarted)
    {
        _tray = new TrayIconService(LoadIconBytes());
        _tray.SettingsRequested += ShowSettings;
        _tray.CaptureToggled += enabled =>
        {
            SetCaptureEnabled(enabled, fromTray: true);
            _mainWindow?.RefreshCaptureState();
        };
        _tray.MainWindowRequested += ShowMainWindow;
        _tray.UpdateRequested += () => _updates?.CheckAsync(interactive: true);
        _tray.AccountRequested += ShowAccount;
        _tray.NotesRequested += ShowNotes;
        _tray.ExitRequested += ExitApp;
        _tray.Show("Fast Translation — 取词已开启");
        if (_settingsService.HasLoadError)
            _tray.ShowBalloon("本机设置读取失败", "已暂停保存语音记录和本机设置，请检查设置文件后重启。");
        if (!captureStarted)
        {
            _tray.ShowBalloon("Fast Translation", "正在重试鼠标监听，仍可使用划词和截图热键。");
        }
    }

    private void RegisterToolHotkeys(TrayIconService tray)
    {
        tray.ScreenshotTranslateRequested += RunScreenshotTranslation;
        tray.SpeechRequested += RunSpeechTranslation;

        // 每项热键单独持有消息窗口，避免重注册时互相覆盖。先显示托盘，注册失败才有气泡。
        _imageHotkey = RegisterToolHotkey(tray, "截图翻译", _settings.ImageHotkey, RunScreenshotTranslation,
            suppressRepeat: true);
        _speechHotkey = RegisterToolHotkey(tray, "语音翻译", _settings.SpeechHotkey, OnSpeechHotkeyPressed,
            suppressRepeat: true);
    }

    private static HotkeyService RegisterToolHotkey(
        TrayIconService tray, string feature, string key, Action pressed, bool suppressRepeat = false)
    {
        var hotkey = new HotkeyService { IsAutoRepeatSuppressed = suppressRepeat };
        hotkey.Pressed += pressed;
        if (!hotkey.Register(key))
        {
            tray.ShowBalloon("Fast Translation", $"{feature}热键 {key} 被占用，请到设置里换一个");
        }
        return hotkey;
    }

    private void StartUpdatesAndPrewarm()
    {
        // 更新器放最后：它只调度一个定时器，而在 UI 存在之前跑的检查，
        // 弹窗会无处可放
        _updates = new UpdateCoordinator(
            Dispatcher,
            PresentUpdate,
            // 手动检查必须看得见：Win11 的通知设置会吞掉托盘气泡。
            // 用主题化的窗口而不是 MessageBox——原生那个不认调色板（v38）
            ShowNotice,
            ExitApp);
        _updates.Start();

        // 预热不阻塞首次显示。失败只记日志，首次使用时 UIA 和浮层仍能按正常路径初始化。
        _ = Task.Run(() =>
        {
            try { UiaSelectionReader.Warmup(); }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"UIA warmup: {ex.GetType().Name}"); }
        });
        Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () =>
        {
            try { _toolbar?.Prewarm(); _card?.Prewarm(); }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"overlay warmup: {ex.GetType().Name}"); }
        });
    }

    /// <summary>
    /// 应用外观（v84/v148）：设置页预览或系统配色变化时立刻重刷，不必重启。
    /// 主窗口可见时通过快照叠加做 220ms 交叉淡出，同时把浮层共享资源与各窗口原生标题栏一并更新。
    /// </summary>
    internal static void ApplyAppearance(string? themeSetting, string? accent)
    {
        var nextTheme = ThemePalette.Resolve(themeSetting);
        var nextAccent = ThemePalette.ResolveAccent(accent);
        var app = Current as App;
        // v148：实际解析出的主题与强调色都没变时跳过（比如只是把「浅色」切到当前也是浅色的
        // 「跟随系统」，或离开设置页时 Unloaded 重复触发 RevertAppearance），避免无意义整窗淡出。
        if (app is { _appearanceApplied: true }
            && nextTheme == ThemePalette.Current
            && nextAccent == ThemePalette.CurrentAccent)
        {
            return;
        }

        void ApplyCore()
        {
            ThemeBridge.Apply(nextTheme, accent);
            if (app is null) return;
            app._appearanceApplied = true;
            // v144/v148：工具条最先创建；三种浮窗通过 DynamicResource 共享 FtTheme.Resources，
            // 只替换一次画刷即可一起重绘，避免每个常驻窗口都重复刷新同一份字典。
            app._toolbar?.RefreshTheme();
            app._mainWindow?.RefreshSettingsAppearance();

            // 已开的非无边框窗口都要重刷标题栏；Show() 之后才建 HWND 的窗口由 WindowChrome.Apply 兜住
            foreach (Window window in app.Windows)
            {
                if (window.WindowStyle == WindowStyle.None) continue;
                try { WindowChrome.SetDarkTitleBar(window, ThemePalette.Current == AppTheme.Dark); }
                catch { /* 只是外观：DWM 拒绝就保留系统默认标题栏 */ }
            }
        }

        if (app?._mainWindow is { } mainWindow && app._appearanceApplied)
            mainWindow.RunThemeTransition(ApplyCore);
        else
            ApplyCore();
    }

    private void OnUserPreferenceChanged(object? sender, Microsoft.Win32.UserPreferenceChangedEventArgs e)
    {
        if (_reallyExiting) return;
        if (e.Category is not (Microsoft.Win32.UserPreferenceCategory.General
            or Microsoft.Win32.UserPreferenceCategory.Color
            or Microsoft.Win32.UserPreferenceCategory.VisualStyle))
        {
            return;
        }

        _ = Dispatcher.BeginInvoke(() =>
        {
            if (_reallyExiting) return;
            var (themeSetting, accent) = _mainWindow is not null
                ? _mainWindow.ActiveAppearanceSettings(_settings)
                : (_settings.Theme, _settings.Accent);
            ApplyAppearance(themeSetting, accent);
        });
    }

    /// <summary>
    /// 把回调切回 UI 线程再执行。后台流程（截图翻译协调器、异步翻译）都不该直接摸 WPF 控件：
    /// 跨线程访问抛的 InvalidOperationException 会被上层的 catch 吞掉，最后只表现为「界面没反应」。
    /// </summary>
    private void OnUiThread(Action action)
    {
        try
        {
            if (Dispatcher.CheckAccess())
            {
                action();
                return;
            }

            _ = Dispatcher.BeginInvoke(action);
        }
        catch (Exception ex)
        {
            Trace($"ui dispatch failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    internal static void Trace(string message)
    {
        try
        {
            File.AppendAllText(
                Path.Combine(Path.GetTempPath(), "ft-uitest-errors.log"),
                $"{DateTime.Now:HH:mm:ss.fff} {message}{Environment.NewLine}");
        }
        catch (Exception ex)
        {
            // 临时日志不可写时只回退到调试输出，不能让诊断本身打断业务。
            System.Diagnostics.Debug.WriteLine($"trace: {ex.GetType().Name}");
        }
    }

    private void ExitApp()
    {
        if (_reallyExiting) return;
        _reallyExiting = true;
        _ = _readAloud?.StopAllAsync();
        _toolbar?.Dispose();
        if (_card is not null) _card.Dismissed -= HideSelectionWindows;
        _writeBackCts?.Cancel();
        _card?.Dispose();
        _imageCoordinator?.Dispose();
        _ocrProvider?.Dispose();
        _imageProvider?.Dispose();
        _imageWindow?.Dispose();
        _imageHotkey?.Dispose();
        _speechHotkey?.Dispose();
        EndSpeechSession(null);
        var documentEnding = _mainWindow?.StopDocumentsAsync() ?? Task.CompletedTask;
        _coordinator?.Dispose();
        _capture?.Dispose();
        _hotkey?.Dispose();
        if (_account is not null) _account.Changed -= OnAccountChanged;
        // UpdateCoordinator 持有 DispatcherTimer 与 HttpClient；进程退出前显式收掉，
        // 否则计时器可能在窗口已关闭后再触发一次检查。
        _updates?.Dispose();
        _updates = null;
        // 只取消不 Dispose：探测循环此刻可能正挂在 Task.Delay 上，Dispose 会让它的注册抛
        // ObjectDisposedException；后台线程随进程退出即可。
        _gatewayProbeCts.Cancel();
        _tray?.Dispose();
        _tray = null;
        // 续签等待只保留消息泵；窗口和托盘不再接受新操作，避免退出期间重新开启采集。
        foreach (var window in Windows.OfType<Window>().ToArray())
        {
            window.IsEnabled = false;
            if (window.IsVisible) window.Hide();
        }
        _ = FinishExitAsync(documentEnding);
    }

    private async Task FinishExitAsync(Task documentEnding)
    {
        // 已发的续签仍使用账号客户端原有超时；不阻塞 Dispatcher，否则无法处理应答并持久化新令牌。
        try
        {
            if (_heartbeat is { } heartbeat) await heartbeat.StopForExitAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            Trace($"heartbeat cleanup: {ex.GetType().Name}");
        }

        // 语音历史关闭时也要等上游结算。文档取消还会补写已完成段，必须在释放网络与退出前等待。
        try
        {
            await Task.WhenAll(documentEnding, _speechEnding, _historySaving).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            Trace($"translation cleanup: {ex.GetType().Name}");
        }
        _accountHttp?.Dispose();
        _accountHttp = null;
        // 文档和划词共用一个文本 provider。退出时不单独释放其中一路，避免打断另一条在途请求。
        _textProvider = null;
        _gatewayHttp?.Dispose();
        _gatewayHttp = null;
        var auth = _authWindow;
        _authWindow = null;
        auth?.CloseProgrammatically();
        _mainWindow?.Close();
        try { _mutex?.ReleaseMutex(); }
        catch (Exception ex)
        {
            // 即使系统句柄已失效，也要让 WPF 走完 OnExit 保存设置。
            System.Diagnostics.Debug.WriteLine($"release mutex: {ex.GetType().Name}");
        }
        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        StopDistribution();
        _heartbeat?.Dispose();
        if (_systemEventsSubscribed)
        {
            Microsoft.Win32.SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
            _systemEventsSubscribed = false;
        }
        // 第二实例没有加载过设置，不能拿默认值覆盖用户在用的 settings.json。
        if (_settingsLoaded && !_settingsService.TrySave(_settings)) Trace("退出时未能保存本机设置。");
        base.OnExit(e);
        // 写完设置再关闭命名句柄，避免下一实例读到旧配置。第二实例也要关句柄，但不拥有互斥量。
        _mutex?.Dispose();
    }

    private static byte[]? LoadIconBytes()
    {
        try
        {
            var resource = Application.GetResourceStream(new Uri("pack://application:,,,/FastTranslation.ico"));
            if (resource is null) return null;
            using var stream = resource.Stream;
            using var ms = new System.IO.MemoryStream();
            stream.CopyTo(ms);
            return ms.ToArray();
        }
        catch
        {
            return null; // 托盘回落到自己绘制的图标
        }
    }
}
