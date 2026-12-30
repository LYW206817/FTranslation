using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Http;
using System.Windows;
using FastTranslation.App.Pages;
using FastTranslation.Core;
using FastTranslation.Core.Account;
using FastTranslation.Core.Notes;
using FastTranslation.Platform.Windows;

namespace FastTranslation.App;

public partial class App
{
    private MainWindow? _mainWindow;
    private AuthWindow? _authWindow;
    private bool _startupRestoring;
    private bool _startupResolved;
    private bool _hasEnteredSignedInWindow;
    private bool _activateAfterRestore;
    private AccountCoordinator? _account;
    private long _visibleAccountGeneration;
    private AccountHeartbeat? _heartbeat;
    private HttpClient? _accountHttp;

    [MemberNotNull(nameof(_account))]
    private AccountApiClient InitializeAccount()
    {
        // 账号续签需要响应系统代理切换；笔记仍走自己的连接池，不能随账号会话一起轮换。
        var accountBase = AccountApiClient.NormalizeBaseUrl(_settings.AccountBaseUrl);
        var timeout = TimeSpan.FromSeconds(20);
        _accountHttp = IsLocalAddress(accountBase)
            ? CreateApiHttpClient(timeout, accountBase)
            : new HttpClient(new WindowsAccountHttpHandler()) { Timeout = timeout };
        var client = new AccountApiClient(_accountHttp, accountBase, Trace);
        var notes = new NotesApiClient(CreateApiHttpClient(timeout, accountBase), accountBase);
        _account = new AccountCoordinator(client, _secrets, notes: notes);
        _account.Changed += OnAccountChanged;
        return client;
    }

    /// <summary>
    /// 发往本机或内网地址的请求不该走系统代理：Windows 上每个请求会先做一次代理自动探测，
    /// 而本机网关根本不需要代理。探测失败/被拒的代价直接算在用户第一次翻译的等待里。
    /// </summary>
    private static HttpClient CreateApiHttpClient(TimeSpan timeout, string baseUrl)
    {
        var handler = new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(5),
            UseProxy = !IsLocalAddress(baseUrl),
        };
        return new HttpClient(handler) { Timeout = timeout };
    }

    private static bool IsLocalAddress(string baseUrl) =>
        Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri)
        && (uri.IsLoopback || (IPAddress.TryParse(uri.Host, out var address) && IPAddress.IsLoopback(address)));

    private MainWindow EnsureMainWindow()
    {
        if (_mainWindow is not null) return _mainWindow;
        var window = new MainWindow(
            _translation!,
            _account!,
            () => _settings,
            _settingsService,
            _secrets,
            _hotkey!,
            _imageHotkey!,
            CreateDocuments,
            enabled => SetCaptureEnabled(enabled, fromTray: false),
            () => _captureEnabled,
            () => _updates?.CheckAsync(interactive: true) ?? Task.CompletedTask,
            ReadAloud);
        window.SettingsRequested += () => ShowPage(MainPageId.Settings);
        window.ScreenshotRequested += RunScreenshotTranslation;
        window.SpeechRequested += RunSpeechTranslation;
        window.HistoryPreferenceChanged += OnHistoryPreferenceChanged;
        window.SpeechAppearanceChanged += ApplySpeechPageAppearance;
        window.SpeechSizePreviewRequested += SetSpeechSizePreview;
        SyncSpeechHistoryOwner();
        window.UseSpeechHistory(_speechStore);
        window.Closing += (_, args) =>
        {
            if (_reallyExiting) return;
            args.Cancel = true;      // 关闭按钮是收进托盘；真正退出在 托盘 → 退出
            window.Hide();
        };
        window.SetSpeechTargetLocked(_speechStarting is not null || _speechCoordinator is not null
            || _speechWindow is { IsPaused: true });
        if (_speechCoordinator is { State: Core.Speech.SpeechCoordinatorState.Streaming } || _speechWindow is { IsPaused: true })
            window.SetSpeechSession(_speechWindow);
        _mainWindow = window;
        return window;
    }

    private void ShowMainWindow() => TryShowMainWindow();

    // 托盘激活与页内跳转共用恢复/登录门禁，恢复未完成时只记录唤醒意图。
    private MainWindow? TryShowMainWindow()
    {
        if (_reallyExiting) return null;
        if (Environment.GetEnvironmentVariable("FT_UITEST") is null)
        {
            if (!_startupResolved)
            {
                _activateAfterRestore = true;
                return null;
            }
            if (_account is not { IsSignedIn: true })
            {
                ShowAuthWindow();
                return null;
            }
        }
        var window = EnsureMainWindow();
        window.Show();
        if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
        window.Activate();
        return window;
    }

    private void ShowAuthWindow() => ShowAuthWindow(requestedMode: null);

    private void ShowAuthWindow(AuthPanelMode? requestedMode)
    {
        if (_reallyExiting) return;
        if (_authWindow is { } existing)
        {
            // 仅当调用方明确指定了模式（如 QA 探针）时才切页；普通唤起保留用户正在填写的注册/重置表单。
            if (requestedMode is { } mode) existing.SetMode(mode);
            if (!existing.IsVisible) existing.Show();
            if (existing.WindowState == WindowState.Minimized) existing.WindowState = WindowState.Normal;
            existing.Activate();
            return;
        }

        var window = new AuthWindow(_account!, requestedMode ?? AuthPanelMode.Login);
        window.Cancelled += () =>
        {
            if (ReferenceEquals(_authWindow, window)) _authWindow = null;
            // OnExplicitShutdown 模式下关掉独立登录窗不会自动结束进程，未登录即退出以免残留在托盘。
            if (!_reallyExiting && _account is not { IsSignedIn: true })
            {
                ExitApp();
            }
        };
        _authWindow = window;
        window.Show();
        window.Activate();
    }

    private void EnterSignedInWindow(bool activate)
    {
        var shouldActivate = activate || _activateAfterRestore;
        _activateAfterRestore = false;
        _hasEnteredSignedInWindow = true;

        var window = EnsureMainWindow();
        window.SetLoginLocked(false);
        var profile = _account?.Session?.Profile;
        window.RefreshAccountStatus(profile?.Email, profile?.PlanDisplay);
        _ = window.RefreshReviewBadgeAsync();
        window.ShowPage(MainPageId.Home);
        if (shouldActivate || !window.IsVisible)
        {
            ShowMainWindow();
        }
    }

    private void ShowNotice(UpdateCheckNotice notice) =>
        NoticeWindow.Show(DialogOwner(), notice.Title, notice.Body, notice.LinkUrl);

    /// <summary>
    /// 更新对话框该挂在哪个窗口上：用户正在用的、属于我们的那一个。检查可能从设置窗口
    /// 发起，而设置窗口是盖在主窗口上的模态窗口——把对话框挂在主窗口上会让它落到错误的
    /// 页面上（用户反馈 2026-10：设置页点检查更新，弹窗盖在使用页上）。没有活动窗口说明
    /// 检查来自托盘；那时应用通常缩在托盘里，没有 Owner，对话框就落到屏幕中央。
    /// </summary>
    private Window? DialogOwner()
    {
        foreach (var window in Windows.OfType<Window>())
        {
            if (window.IsVisible && window.IsActive) return window;
        }
        if (_mainWindow is { IsVisible: true }) return _mainWindow;
        return _authWindow is { IsVisible: true } ? _authWindow : null;
    }

    /// <summary>
    /// 账号状态会碰到的东西都在这里：底部那一行，以及账号窗口打开时通过协调器的事件
    /// 重新读取自己的副本。
    /// </summary>
    private void OnAccountChanged()
    {
        // v127: 文档链路会在后台线程刷新令牌并触发 Changed；直接改侧边栏文本会抛
        // InvalidOperationException，异常又被调用方吞掉，表现为额度/账号状态不刷新。
        if (!Dispatcher.CheckAccess())
        {
            _ = Dispatcher.BeginInvoke(new Action(OnAccountChanged));
            return;
        }
        var generation = _account?.SessionGeneration ?? 0;
        if (_visibleAccountGeneration != generation)
        {
            _visibleAccountGeneration = generation;
            _ = _readAloud?.StopAllAsync();
            HideSelectionWindows();
            CancelScreenshot();
            _mainWindow?.ResetAccountPages();
        }
        SyncSpeechHistoryOwner();
        var profile = _account?.Session?.Profile;
        _mainWindow?.RefreshAccountStatus(profile?.Email, profile?.PlanDisplay);
        _ = _mainWindow?.RefreshReviewBadgeAsync();
        // 启动恢复期间 TryRestoreAsync 可能在最终定态前先触发一次临时会话写入，等 StartInitialAuthFlowAsync 统一落窗。
        if (_startupRestoring) return;
        _heartbeat?.SyncSession();
        ApplyLoginGate();
    }

    /// <summary>
    /// v186：启动时先恢复本地会话再决定落哪个窗口——已登录直接打开主窗口首页，未登录只弹独立登录窗。
    /// 这样未登录不会先闪一下主界面，也避免后台恢复期反复弹框。
    /// </summary>
    private async Task StartInitialAuthFlowAsync()
    {
        _startupRestoring = true;
        try
        {
            await RestoreAccountCoreAsync();
        }
        finally
        {
            OnUiThread(() =>
            {
                _startupRestoring = false;
                _startupResolved = true;
                if (_reallyExiting) return;

                // v222：恢复阶段的临时会话可能仍需轮换令牌，定态后才允许心跳参与续签。
                _heartbeat?.SyncSession();
                if (_account is { IsSignedIn: true })
                {
                    EnterSignedInWindow(activate: true);
                }
                else
                {
                    _activateAfterRestore = false;
                    ShowAuthWindow();
                }
            });
        }
    }

    private async Task RestoreAccountCoreAsync()
    {
        if (_account is null) return;
        try
        {
            await _account.TryRestoreAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            Trace($"account restore: {ex}");
        }
    }

    private async Task RestoreAccountAsync()
    {
        await RestoreAccountCoreAsync();
        // Core 一路 ConfigureAwait(false)，续跑可能已经不在 UI 线程上；登录墙是窗口，必须调度回去
        _ = Dispatcher.BeginInvoke(ApplyLoginGate);
    }

    /// <summary>
    /// v185/v186：登录闸门。未登录时隐藏主窗口并弹独立登录弹窗；
    /// 登录成功后关闭登录弹窗再打开主窗口首页（已进入主窗口后的资料/额度刷新不抢回首页）。
    /// </summary>
    /// <remarks>
    /// `FT_UITEST` 是只在本机探针里设置的截图钩子，它要能停在任意页取证；
    /// 只有开发探针会带这个环境变量，普通启动不受影响。
    /// </remarks>
    private void ApplyLoginGate()
    {
        if (Environment.GetEnvironmentVariable("FT_UITEST") is not null) return;
        if (_reallyExiting) return;

        if (_account is { IsSignedIn: true })
        {
            // 先关闭独立登录弹窗再开主窗口，避免两扇大窗在屏幕上重叠。
            if (_authWindow is { } auth)
            {
                _authWindow = null;
                auth.CloseProgrammatically();
            }

            if (!_hasEnteredSignedInWindow)
            {
                EnterSignedInWindow(activate: true);
            }
            else
            {
                _mainWindow?.SetLoginLocked(false);
            }
            return;
        }

        _hasEnteredSignedInWindow = false;
        // 身份变化时已清理个人页面和截图，登录墙仍负责关闭语音与主窗。
        EndSpeechSession(null);
        _mainWindow?.SetLoginLocked(true);
        _mainWindow?.Hide();
        ShowAuthWindow();
    }

    // 托盘「账号」与各处「先登录」引导的目的地：菜单项写的就是「账号」，落点必须是账号页(v98)
    private void ShowAccount() => ShowPage(MainPageId.Account);

    private void ShowNotes() => ShowPage(MainPageId.Word);

    private void ShowSettings() => ShowPage(MainPageId.Settings);

    /// <summary>文档翻译页（v72）。</summary>
    private void ShowDocument() => ShowPage(MainPageId.Document);

    /// <summary>应用内每个目的地现在都是单窗口的一个页面了（设计 D13）。</summary>
    private void ShowPage(MainPageId page)
    {
        var window = TryShowMainWindow();
        if (window is null) return;
        window.ShowPage(page);
    }

    private bool _elevationPending;

    internal async Task RestartElevatedAsync()
    {
        if (_elevationPending || _reallyExiting || WindowPrivilege.IsElevated) return;
        bool CanRestart() => !_reallyExiting && _startupResolved && _settingsLoaded && !HasPendingWork
            && _historySaving.IsCompleted && !ClipboardService.HasPendingOperation
            && _mainWindow is { CanRestartFromSettings: true };
        _elevationPending = true;
        try
        {
            var result = await ElevationHandoff.RequestAsync(CanRestart);
            if (_reallyExiting) return;
            if (result == ElevationResult.Ready)
            {
                ExitApp();
                return;
            }
            ToastWindow.Show(result switch
            {
                ElevationResult.Canceled => "已取消管理员模式，当前窗口仍可使用。",
                ElevationResult.Busy => "请先保存设置、处理首页输入并等待正在进行的任务结束，再重新启动。",
                _ => "未能以当前 Windows 账号启动管理员模式，已保留普通权限窗口。",
            });
        }
        finally { _elevationPending = false; }
    }

    // 更新窗口下载时全局热键仍可启动翻译。以交接安装包的时刻为准，不能只在弹窗前查一次。
    private bool HasPendingWork => _speechStarting is not null || _speechCoordinator is not null
        || !_speechEnding.IsCompleted || _speechWindow is { IsPaused: true }
        || _imageCoordinator is { IsBusy: true } || _coordinator is { IsBusy: true }
        || _writeBackCts is not null || _mainWindow is { IsTranslating: true }
        || _account is { HasPendingNoteWrites: true };

    /// <summary>
    /// 「存在新版本」的唯一入口。只有确认过、校验过的下载才会到达调用方，也只有到那时
    /// 应用才交给安装程序并退出——安装程序自己会启动新构建，所以再回到这里会和它抢。
    /// </summary>
    private void PresentUpdate(UpdateManifest manifest, ReleaseVersion currentVersion)
    {
        // v202: 无签名或尚未嵌入发布公钥时，只允许打开固定的官方下载页。
        var window = new UpdateWindow(manifest, currentVersion,
            UpdateCoordinator.IsInstalledCopy() && UpdateCoordinator.IsPublisherManifest(manifest));
        if (DialogOwner() is { } owner)
        {
            window.Owner = owner;
        }
        else
        {
            // 没有 Owner 的 CenterOwner 窗口会落在任意位置；定时器触发时
            // 应用通常正缩在托盘里
            window.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }

        if (window.ShowDialog() != true) return;
        var installer = window.DownloadedPath;
        if (string.IsNullOrEmpty(installer) || _updates is null) return;

        if (HasPendingWork)
        {
            NoticeWindow.Show(DialogOwner(), "已暂缓安装", "翻译或保存还未结束。请先完成当前任务，再从设置中检查更新。");
            return;
        }
        if (!_updates.ApplyUpdate(manifest, installer, out var error))
        {
            UpdateLog.Write($"apply failed: {error}");
            _tray?.ShowBalloon("更新失败", "无法启动安装程序，请到下载页手动更新。");
        }
    }
}
