using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using FastTranslation.Core;
using FastTranslation.Core.Account;
using FastTranslation.Core.Documents;

namespace FastTranslation.App.Pages;

/// <summary>将文档回调绑定到发起操作的页面，避免切换账号后命中新页面。</summary>
public delegate DocumentTranslationCoordinator DocumentCoordinatorFactory(Action<DocumentJobResult> present,
    Action<string> reportError, Action<double, int, int> progress);

/// <summary>
/// 文档翻译页（v72，设计 §8.3）：选文件 → 预检段数与预计消耗 → 逐段翻译 → 落地 + 未译段清单。
/// <para>
/// 页面只负责「让用户看见」：真正的编排在 <see cref="DocumentTranslationCoordinator"/> 里，
/// 它把成功 / 错误 / 进度三个回调交给外面，所以这个类不碰翻译逻辑，只把回调画到控件上。
/// </para>
/// <para>
/// 同一账号内页面会复用：一次只跑一份文档，切走再切回来时
/// 进度与清单都还在——用户不会因为点了一下别的标签就丢掉跑到一半的作业。
/// </para>
/// </summary>
public partial class DocumentPage : UserControl
{
    private readonly DocumentCoordinatorFactory _createDocuments;
    private CancellationTokenSource? _previewCts;
    private long _quotaRequest;
    private readonly long _ownerGeneration;
    private bool _detached;
    private Task _runCompletion = Task.CompletedTask;
    private bool IsCurrentAccount => !_detached && _ownerGeneration == _account.SessionGeneration;
    private readonly AccountCoordinator _account;
    private readonly Func<AppSettings> _settings;
    private readonly SettingsService _settingsService;
    private readonly DispatcherTimer _progressTimer = new() { Interval = TimeSpan.FromMilliseconds(100) };

    private string? _path;
    private DocumentPreview? _preview;
    private DocumentJobResult? _lastResult;
    private CancellationTokenSource? _cts;
    private int? _remainingChars;
    private bool _running;

    internal bool IsRunning => _running;

    // 进度回调在后台线程上、每秒可以有几十次，攒着由计时器每 100ms 刷一次：
    // 每来一次就 Dispatcher 排队会让 200 页文档译完时 UI 线程还积着一堆过期的更新。
    private double _pendingFraction;
    private int _pendingDone;
    private int _pendingTotal;
    private bool _progressDirty;

    public DocumentPage(
        DocumentCoordinatorFactory documents,
        AccountCoordinator account,
        Func<AppSettings> settings,
        SettingsService settingsService)
    {
        InitializeComponent();

        _account = account;
        _ownerGeneration = account.SessionGeneration;
        _createDocuments = documents;
        _settings = settings;
        _settingsService = settingsService;

        LoadLanguages();
        RestoreLastFolder();
        _progressTimer.Tick += (_, _) => FlushProgress();
        // v86：构造里不再自己 Reload。宿主每次切到本页都会调 Reload（MainWindow.RefreshPage），
        // 首次显示也一样；而窗口一建好就会把各页提前构造（MainWindow.PrebuildPages），
        // 留在这里等于启动时就朝服务端问一次额度。
    }

    /// <summary>页面每次被切到前台时调（<c>MainWindow.RefreshPage</c>）。正在跑的时候不重读额度。</summary>
    public void Reload()
    {
        if (!_running) _ = RefreshQuotaAsync();
    }

    // ── 下面三个由 MainWindow 转发 coordinator 的回调 ─────────────────────────

    /// <summary>作业成功落地。译文文件已经在磁盘上了，这里只把结果与未译段摆出来。</summary>
    public void Present(DocumentJobResult result)
    {
        RunOnUi(() =>
        {
            _lastResult = result;
            RetryButton.IsEnabled = result.CanRetry;
            if (result.Warning is { } warning) ReportError(warning);
            ProgressCard.Visibility = Visibility.Visible;
            ProgressText.Text = string.Format(
                CultureInfo.InvariantCulture, "已完成 {0} / {1} 段", result.TotalSegments, result.TotalSegments);
            SetProgress(1d);

            ResultCard.Visibility = Visibility.Visible;
            ResultText.Text = string.Format(
                CultureInfo.InvariantCulture,
                "{0} · {1} 段 · 计 {2:N0} 字符",
                Path.GetFileName(result.OutputPath),
                result.TotalSegments,
                result.Chars);

            FailedCard.Visibility = result.Failed.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            FailedTitle.Text = string.Format(CultureInfo.InvariantCulture, "有 {0} 段没译成", result.Failed.Count);
            FailedList.ItemsSource = result.Failed;

            // 未译清单在页面最下面，而窗口高度装不下"进度 + 结果 + 清单"三张卡：
            // 不滚过去的话，有段落没译成时用户看到的和全部译成时一模一样。
            // 必须等这一轮布局跑完再滚——Visibility 刚改，此刻卡片还没有高度。
            if (result.Failed.Count > 0)
            {
                Dispatcher.BeginInvoke(
                    DispatcherPriority.Loaded, new Action(() => FailedCard.BringIntoView()));
            }
        });
    }

    /// <summary>失败或预检不通过的文案。重试入口留在页面上，用户不用重新选文件。</summary>
    public void ReportError(string message)
    {
        RunOnUi(() =>
        {
            ErrorCard.Visibility = Visibility.Visible;
            ErrorText.Text = message;
        });
    }

    /// <summary>进度回调节流入口：只记下最新值，真正的刷新交给计时器。</summary>
    public void ReportProgress(double fraction, int done, int total)
    {
        _pendingFraction = fraction;
        _pendingDone = done;
        _pendingTotal = total;
        _progressDirty = true;
        RunOnUi(() =>
        {
            // 进度卡在这里就露出来：coordinator 第一次报进度时作业已经开工，
            // 而 RunAsync 只负责重置数值——它可能在报进度之后才轮到 UI 线程。
            ProgressCard.Visibility = Visibility.Visible;
            if (_progressTimer.IsEnabled) return;
            _progressTimer.Start();
        });
    }

    // ── 选文件 ───────────────────────────────────────────────────────────────

    private void Pick_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择要翻译的文档",
            Filter = "可翻译的文档|*.docx;*.txt;*.md|所有文件|*.*",
            CheckFileExists = true,
        };

        var folder = _settings().DocumentLastFolder;
        if (!string.IsNullOrWhiteSpace(folder) && Directory.Exists(folder)) dialog.InitialDirectory = folder;

        if (dialog.ShowDialog(Window.GetWindow(this)) == true) Select(dialog.FileName);
    }

    private void DropZone_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = TryGetDroppedPath(e.Data) is null ? DragDropEffects.None : DragDropEffects.Copy;
        e.Handled = true;
    }

    private void DropZone_Drop(object sender, DragEventArgs e)
    {
        var path = TryGetDroppedPath(e.Data);
        if (path is not null) Select(path);
        e.Handled = true;
    }

    private static string? TryGetDroppedPath(IDataObject? data)
    {
        if (data is null || !data.GetDataPresent(DataFormats.FileDrop)) return null;
        if (data.GetData(DataFormats.FileDrop) is not string[] { Length: > 0 } paths) return null;

        // 只认第一个文件，且必须是我们支持的扩展名：把整个文件夹拖进来时应当明确拒绝，
        // 而不是挑一个看起来像文档的文件偷偷开始翻译。
        return File.Exists(paths[0]) && DocumentFormats.TryFromPath(paths[0], out _) ? paths[0] : null;
    }

    private void Select(string path)
    {
        if (_running)
        {
            // v210: 运行中换文件只提示，不动正在跑的作业。
            RunOnUi(() =>
            {
                ErrorCard.Visibility = Visibility.Visible;
                ErrorText.Text = "正在翻译，请先取消或等它跑完";
            });
            return;
        }

        CancelPreview();
        _path = path;
        _preview = null;
        _lastResult = null;

        ResultCard.Visibility = Visibility.Collapsed;
        FailedCard.Visibility = Visibility.Collapsed;
        ErrorCard.Visibility = Visibility.Collapsed;
        ProgressCard.Visibility = Visibility.Collapsed;
        StartButton.IsEnabled = true;
        DropTitle.Text = Path.GetFileName(path);
        DropMeta.Text = "解析中…";

        var folder = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(folder) && folder != _settings().DocumentLastFolder)
        {
            _settings().DocumentLastFolder = folder;
            // 记住目录是辅助偏好，配置不可写时也要继续预览这份文档。
            if (!_settingsService.TrySave(_settings())) ToastWindow.Show("未能记住上次打开的目录。");
        }

        _ = PreviewAsync(path);
    }

    private void CancelPreview()
    {
        var preview = _previewCts;
        _previewCts = null;
        preview?.Cancel();
    }

    private async Task PreviewAsync(string path)
    {
        using var preview = new CancellationTokenSource();
        _previewCts = preview;
        // 账号变化可能先于 Dispatcher 清理页面。释放令牌之前始终撤掉自己持有的引用。
        string? error = null;
        DocumentPreview? result;
        try
        {
            var documents = _createDocuments(_ => { }, message => error = message, (_, _, _) => { });
            result = await documents.PreviewAsync(path, preview.Token);
            if (!ReferenceEquals(_previewCts, preview) || !IsCurrentAccount) return;
        }
        catch (Exception ex)
        {
            App.Trace($"document preview failed: {ex.GetType().Name}");
            if (ReferenceEquals(_previewCts, preview) && IsCurrentAccount) ReportError("无法预览文档，请重新选择。");
            return;
        }
        finally
        {
            if (ReferenceEquals(_previewCts, preview)) _previewCts = null;
        }
        if (result is null)
        {
            DropMeta.Text = "未能解析文档";
            if (error is not null) ReportError(error);
            return;
        }
        _preview = result;
        DropMeta.Text = string.Format(CultureInfo.InvariantCulture, "{0} · {1} 段 · 预计消耗 {2:N0} 字符",
            FormatSize(result.FileSize), result.TotalSegments, result.Chars);
        UpdateQuotaText();
        await RefreshQuotaAsync();
    }

    private static string FormatSize(long bytes) => bytes >= 1024 * 1024
        ? string.Format(CultureInfo.InvariantCulture, "{0:N1} MB", bytes / (1024d * 1024d))
        : string.Format(CultureInfo.InvariantCulture, "{0:N0} KB", Math.Max(1, bytes / 1024d));

    // ── 额度与语言 ──────────────────────────────────────────────────────────

    private async Task RefreshQuotaAsync()
    {
        if (!IsCurrentAccount) return;
        if (!_account.IsSignedIn)
        {
            _remainingChars = null;
            RunOnUi(UpdateQuotaText);
            return;
        }

        var request = ++_quotaRequest;
        var usage = await _account.ReadUsageAsync(CancellationToken.None);
        if (!IsCurrentAccount || request != _quotaRequest) return;
        _remainingChars = usage.Succeeded ? usage.Value!.RemainingMonthlyChars : null;
        RunOnUi(UpdateQuotaText);
    }

    private void UpdateQuotaText()
    {
        if (!_account.IsSignedIn)
        {
            QuotaText.Text = "未登录：先在「账号」页登录后再翻译文档。";
            return;
        }

        if (_remainingChars is not { } remaining)
        {
            QuotaText.Text = "月度额度读取失败，这次不做预检。";
            return;
        }

        var line = string.Format(CultureInfo.InvariantCulture, "本月剩余 {0:N0} 字符", remaining);
        if (_preview is { Chars: > 0 } preview)
        {
            var percent = Math.Round(preview.Chars * 100d / remaining, 0);
            line += string.Format(
                CultureInfo.InvariantCulture,
                "，这份约 {0:N0} 字符（占 {1:N0}%）",
                preview.Chars,
                percent);
        }

        QuotaText.Text = line;
    }

    private void LoadLanguages()
    {
        foreach (var language in LanguageCatalog.Languages)
        {
            TargetCombo.Items.Add(new ComboBoxItem { Content = language.DisplayName, Tag = language.Code });
        }

        SelectTag(_settings().DocumentTargetLanguage);
    }

    private void SelectTag(string tag)
    {
        for (var i = 0; i < TargetCombo.Items.Count; i++)
        {
            if (TargetCombo.Items[i] is ComboBoxItem item && (string)item.Tag == tag)
            {
                TargetCombo.SelectedIndex = i;
                return;
            }
        }

        SelectTag(LanguageCatalog.EnglishCode);
    }

    private string TargetLanguage =>
        TargetCombo.SelectedItem is ComboBoxItem { Tag: string code } ? code : LanguageCatalog.EnglishCode;

    private void TargetCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded) return;

        _settings().DocumentTargetLanguage = TargetLanguage;
        if (!_settingsService.TrySave(_settings())) ToastWindow.Show("文档翻译方向仅本次生效，未能保存到本机。");
    }

    private void RestoreLastFolder()
    {
        var language = LanguageCatalog.TryGet(_settings().DocumentTargetLanguage, out var info)
            ? info.DisplayName
            : _settings().DocumentTargetLanguage;
        DropMeta.Text = "目标语言：" + language;
    }

    // ── 翻译 ────────────────────────────────────────────────────────────────

    private void Start_Click(object sender, RoutedEventArgs e)
    {
        if (!_running) _runCompletion = RunFromButtonAsync(null);
    }

    private void Retry_Click(object sender, RoutedEventArgs e)
    {
        if (!_running && _lastResult is { CanRetry: true } previous)
            _runCompletion = RunFromButtonAsync(previous);
    }

    private async Task RunFromButtonAsync(DocumentJobResult? previous)
    {
        try
        {
            await RunAsync(previous);
        }
        catch (Exception ex)
        {
            // 协调器已经消化了业务错误；到这里的是意外异常，英文栈留给诊断日志。
            App.Trace($"document run failed: {ex.GetType().Name}: {ex.Message}");
            ReportError("文档翻译遇到意外错误，请重试。");
        }
    }

    private async Task RunAsync(DocumentJobResult? previous)
    {
        if (!IsCurrentAccount || _path is not { } path || _running) return;

        // v184：未登录不翻译文档。判定必须在选文件 / 预检之后、作业开始之前：
        // 换文档、读额度都不该在未登录时白跑一轮网络。
        if (_account is not { IsSignedIn: true })
        {
            ReportError("未登录：先在「账号」页登录后再翻译文档。");
            return;
        }

        BeginRun(previous);
        _running = true;
        using var run = new CancellationTokenSource();
        _cts = run;
        try
        {
            DocumentJobResult? result = null;
            string? error = null;
            var documents = _createDocuments(value => result = value, message => error = message,
                (fraction, done, total) => RunOnUi(() =>
                {
                    if (ReferenceEquals(_cts, run) && !run.IsCancellationRequested)
                        ReportProgress(fraction, done, total);
                }));
            if (previous is null)
                await documents.RunAsync(path, TargetLanguage, _remainingChars, run.Token);
            else
                await documents.RetryAsync(path, TargetLanguage, _remainingChars, previous, run.Token);
            if (!ReferenceEquals(_cts, run) || !IsCurrentAccount) return;
            if (result is not null) Present(result);
            if (error is not null) ReportError(error);
        }
        finally
        {
            // 成功、失败、取消共用唯一的收尾点。展示文案不再有权取消作业。
            if (ReferenceEquals(_cts, run))
            {
                EndRun();
                await RefreshQuotaAsync();
            }
        }
    }

    private void BeginRun(DocumentJobResult? previous)
    {
        if (_previewCts is not null) RestoreLastFolder();
        CancelPreview();
        _lastResult = previous;
        StartButton.IsEnabled = false;
        TargetCombo.IsEnabled = false;
        RetryButton.IsEnabled = false;
        ResultCard.Visibility = FailedCard.Visibility = ErrorCard.Visibility = Visibility.Collapsed;
        CancelButton.Visibility = ProgressCard.Visibility = Visibility.Visible;
        _pendingDone = 0;
        _pendingTotal = _preview?.TotalSegments ?? 0;
        SetProgress(0);
    }

    /// <summary>换账号或退出时停用本页，返回等待最后一批已译段落盘的任务。</summary>
    internal Task DetachAsync()
    {
        _detached = true;
        CancelPreview();
        _progressTimer.Stop();
        _cts?.Cancel();
        return _runCompletion;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        // 取消后断点留着，下次对同一份文件再点开始会从已译完的地方接着译。
        _cts?.Cancel();
        CancelButton.Visibility = Visibility.Collapsed;
    }

    private void EndRun()
    {
        _running = false;
        _progressTimer.Stop();
        _progressDirty = false;
        CancelButton.Visibility = Visibility.Collapsed;
        StartButton.IsEnabled = _path is not null;
        TargetCombo.IsEnabled = true;
        RetryButton.IsEnabled = _lastResult?.CanRetry == true;
        if (_lastResult is { FailedSegments: > 0 }) FailedCard.Visibility = ResultCard.Visibility = Visibility.Visible;
        _cts = null;
    }

    // ── 完成态 ──────────────────────────────────────────────────────────────

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        if (_lastResult is not { } result) return;

        try
        {
            // explorer /select 会打开文件夹并选中译文，比只 ShellExecute 目录更省一步手动查找。
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = "/select,\"" + result.OutputPath + "\"",
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            App.Trace($"document open folder failed: {ex.GetType().Name}: {ex.Message}");
            ReportError("无法打开译文所在的位置，请到输出目录手动查看。");
        }
    }

    private void Again_Click(object sender, RoutedEventArgs e)
    {
        if (_running) return;
        CancelPreview();
        _path = null;
        _preview = null;
        _lastResult = null;
        DropTitle.Text = "把 docx / txt / md 拖到这里";
        StartButton.IsEnabled = false;
        ResultCard.Visibility = Visibility.Collapsed;
        FailedCard.Visibility = Visibility.Collapsed;
        ErrorCard.Visibility = Visibility.Collapsed;
        ProgressCard.Visibility = Visibility.Collapsed;
        RestoreLastFolder();
    }

    // ── 进度刷新 ────────────────────────────────────────────────────────────

    private void FlushProgress()
    {
        if (!_progressDirty)
        {
            _progressTimer.Stop();
            return;
        }

        _progressDirty = false;
        SetProgress(_pendingFraction);
        ProgressText.Text = _pendingTotal == 0
            ? "解析中…"
            : string.Format(CultureInfo.InvariantCulture, "已完成 {0} / {1} 段", _pendingDone, _pendingTotal);
    }

    private void SetProgress(double fraction)
    {
        Progress.Value = Math.Clamp(fraction, 0d, 1d);
    }

    private void RunOnUi(Action action)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => RunOnUi(action));
            return;
        }
        if (IsCurrentAccount) action();
    }
}
