using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using FastTranslation.Core;
using FastTranslation.Core.Lexicon;

namespace FastTranslation.Platform.Windows;

/// <summary>
/// 结果卡：翻译中显示加载状态，结束后显示译文和
/// 复制 / 替换原文 / 插入译文 操作以及一个显式的 ✕ 关闭。点击外部关闭。
/// </summary>
public sealed partial class ResultCardWindow : IDisposable
{
    private const int SelectionGapPixels = 10;
    private const int CursorGapPixels = 20;
    private const int EstimatedHeightDip = 160;
    private const int BottomReserveDip = 180;
    private const int MaxSenses = 4;
    private const int MaxDefinitionsPerSense = 6;
    private const int MaxForms = 4;

    private readonly Window _window;
    private readonly Ellipse _spinner;
    private readonly RotateTransform _spinnerRotate = new();
    private readonly DispatcherTimer _noticeTimer = new() { Interval = TimeSpan.FromSeconds(2.5) };
    private readonly DispatcherTimer _copyTimer = new() { Interval = TimeSpan.FromSeconds(1.5) };
    private ScreenPoint _lastAnchor;
    private ScreenRect? _lastRect;
    private bool _hasPosition;
    private TranslationResult? _result;
    private StackPanel DictionaryPanel => _reading.Dictionary;

    public event Action? CopyRequested;
    public event Action? ReplaceRequested;
    public event Action? InsertRequested;
    public event Action? SaveRequested;
    public event Action? RetryRequested;
    public event Action<string>? TargetLanguageRequested;
    public event Action? Dismissed;

    public ResultCardWindow() : this(null) { }

    public ResultCardWindow(WindowsReadAloud? readAloud)
    {
        _readSource.Connect(readAloud, "朗读原文");
        _readTarget.Connect(readAloud, "朗读译文");
        _spinner = CreateSpinner(_spinnerRotate);
        _window = OverlayWindows.Create(CreateContent(), SizeToContent.Height);
        _window.Background = Brushes.Transparent;
        _window.PreviewKeyDown += Window_PreviewKeyDown;
        _window.PreviewMouseDown += Window_PreviewMouseDown;
        _window.Closing += Window_Closing;
        OverlayWindows.DismissOnEscape(_window, Dismiss);
        _noticeTimer.Tick += (_, _) => Hide();
        _copyTimer.Tick += (_, _) => SetCopyState(false);
    }

    private static Visibility Visible(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;

    private static Ellipse CreateSpinner(RotateTransform rotation) => new Ellipse
        {
            Width = 14,
            Height = 14,
            StrokeThickness = 2,
            StrokeDashArray = new DoubleCollection { 6, 2.5 },
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed,
            Margin = new Thickness(0, 1, 8, 0),
            RenderTransform = rotation,
            RenderTransformOrigin = new Point(0.5, 0.5),
        }.Bind(Shape.StrokeProperty, FtTheme.Keys.Brand);

    private void StartSpinner()
    {
        _spinner.Visibility = Visibility.Visible;
        _spinnerRotate.BeginAnimation(RotateTransform.AngleProperty, new DoubleAnimation
        {
            From = 0, To = 360, Duration = TimeSpan.FromSeconds(0.8),
            RepeatBehavior = RepeatBehavior.Forever,
        });
    }

    private void StopSpinner()
    {
        _spinnerRotate.BeginAnimation(RotateTransform.AngleProperty, null);
        _spinner.Visibility = Visibility.Collapsed;
    }

    private void Reset()
    {
        _languages.IsOpen = false;
        _noticeTimer.Stop();
        StopSpinner();
        _result = null;
        _readSource.SetText(null);
        _readTarget.SetText(null);
        _reading.Reset("", "");
        SetCopyState(false);
        _mark.ToolTip = "Fast Translation";
        _from.Text = _to.Text = _status.Text = "";
        _copyButton.Visibility = _saveButton.Visibility = _retry.Visibility = Visibility.Collapsed;
        _insertButton.Visibility = _replaceButton.Visibility = _targetGroup.Visibility = Visibility.Collapsed;
        _toggle.Visibility = _expand.Visibility = _modes.Visibility = Visibility.Collapsed;
        _footer.Visibility = _header.Visibility = Visibility.Visible;
        _status.Visibility = Visibility.Collapsed;
        _scroll.ScrollToTop();
    }

    public void ShowLoading(string previewText, CapturedSelection selection) => ShowLoading(previewText, selection, null);

    /// <summary>等待当前译文时仍可切换目标语言。方向仅用于显示，重新翻译由选区协调器取消旧请求。</summary>
    public void ShowLoading(string previewText, CapturedSelection selection, string? direction)
    {
        Reset();
        if (TargetLanguageRequested is not null && !string.IsNullOrWhiteSpace(selection.Text))
            SetDirection(direction, "自动");
        _reading.Reset(previewText, "正在翻译…");
        if (_reading.LongForm)
        {
            _reading.Switch(CardView.Source);
            SetStatus("正在翻译…");
        }
        UpdateControls();
        StartSpinner();
        PresentAt(selection);
    }

    private void SetStatus(string? status)
    {
        _status.Visibility = Visible(!string.IsNullOrWhiteSpace(status));
        _status.Text = status ?? "";
        _status.Margin = new Thickness(0, 0, 0, 8);
    }

    private void SetWriteBackActions(CapturedSelection selection, bool enabled)
    {
        var visible = enabled && (selection.IsWritable || selection.IsUnverifiedEditor);
        var canWrite = visible && selection.CanWriteBack;
        foreach (var button in new[] { _insertButton, _replaceButton })
        {
            button.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            button.IsEnabled = canWrite;
            button.ToolTip = visible && !canWrite ? "未能定位原选区，请重新划选" : null;
            ToolTipService.SetShowOnDisabled(button, true);
        }
    }

    public void ShowResult(TranslationResult result, CapturedSelection selection, string? direction = null) =>
        ShowResult(result, selection, direction, writeBackEnabled: true);

    /// <summary>失败后保留原文、译文和显式复制，从失效选区移除写回入口。</summary>
    public void CompleteWriteBack(WriteBackOutcome outcome, TranslationResult result, CapturedSelection selection,
        string? direction)
    {
        if (outcome is WriteBackOutcome.Replaced or WriteBackOutcome.Inserted) return;
        ShowResult(result, selection, direction, writeBackEnabled: false);
        SetStatus(outcome switch
        {
            WriteBackOutcome.AbortedForeground => "原窗口已失去焦点，可复制译文",
            WriteBackOutcome.AbortedValidation => "原选区已变化，请重新划选或复制译文",
            WriteBackOutcome.NotApplicable => "当前无法安全写入，请手动复制译文。",
            _ => "无法确认是否已写入，请先检查原输入框。",
        });
        ClampAfterLayout();
    }

    public void ShowResult(TranslationResult result, CapturedSelection selection, string? direction, bool writeBackEnabled)
    {
        Reset();
        _result = result;
        if (result.Succeeded)
        {
            SetDirection(direction, result.TargetLanguage);
            // 两侧都读本次结果的完整文本，切换阅读视图不重置播放，也不跟随下拉框的临时选择。
            _readSource.SetText(result.RequestText);
            _readTarget.SetText(result.TranslatedText, result.TargetLanguage);
            _reading.Reset(result.RequestText, result.TranslatedText, result.Dictionary is { Senses.Count: > 0 },
                result.TargetLanguage);
            if (result.Dictionary is { Senses.Count: > 0 } dictionary) RenderDictionary(dictionary, result.RequestText);
            _mark.ToolTip = "Fast Translation\n" + StatusLine(result);
            _saveButton.Visibility = _copyButton.Visibility = Visibility.Visible;
            SetStatus(result.Notice);
            SetWriteBackActions(selection, writeBackEnabled);
        }
        else
        {
            _reading.Reset(result.RequestText, "");
            if (_reading.LongForm) _reading.Switch(CardView.Source);
            var error = result.Error!;
            // 手动重试会生成新的操作 ID。已经受理但结果不明的请求不能当作普通断网重发。
            var retryable = error.Code is TranslationErrorCode.Network or TranslationErrorCode.RateLimited
                or TranslationErrorCode.ServerError;
            _retry.Visibility = Visible(retryable && !string.IsNullOrWhiteSpace(selection.Text) && RetryRequested is not null);
            SetStatus(error.Code == TranslationErrorCode.GatewayResultUnavailable
                ? $"{error.Message}。重新翻译可能再次消耗额度。" : error.Message);
        }
        UpdateControls();
        PresentAt(selection);
    }

    private void PresentAt(CapturedSelection selection)
    {
        if (!_window.IsVisible || _lastAnchor != selection.Anchor)
            ShowAt(selection.Anchor, selection.Rects.Count > 0 ? selection.Rects[0] : null);
        else
        {
            MeasureCard();
            ClampAfterLayout();
        }
    }

    public void ShowCopied() => SetCopyState(true);

    private void SetCopyState(bool copied)
    {
        _copyTimer.Stop();
        var sourceOnly = _reading.View == CardView.Source;
        var label = copied ? "已复制" : sourceOnly ? "复制译文" : "复制";
        var icon = copied ? ResultCardVisuals.Done : sourceOnly ? null : ResultCardVisuals.Copy;
        ResultCardVisuals.SetAction(_copyButton, label, label, icon, true);
        if (copied) _copyTimer.Start();
    }

    public void ShowAt(ScreenPoint anchor, ScreenRect? selectionRect)
    {
        // 剪贴板兜底的捕获带的是默认锚点(没有矩形)——不处理的话，
        // 卡片会出现在屏幕左上角(bugbot P1)
        if (anchor.X == 0 && anchor.Y == 0 && selectionRect is null)
        {
            anchor = WindowsSelectionCapture.CurrentCursorPoint();
        }

        // v129: 位置全部按物理像素算，再用 SetWindowPos 落到目标显示器。混合缩放时
        // WPF 的 Left/Top 会按窗口当前 DPI 换算，窗口还在主屏时直接赋目标屏的 DIP
        // 会被按旧 DPI 解读，落到错误的位置。
        var monitor = MonitorWorkArea.ForPoint(anchor);
        _lastAnchor = anchor;
        _lastRect = selectionRect;
        _hasPosition = true;
        MeasureCard();
        var (x, y) = InitialPosition(anchor, selectionRect, monitor);

        // DIP 只是首次 Show 的近似落点；句柄建好后立刻用物理坐标纠正。
        _window.Left = x / monitor.ScaleX;
        _window.Top = y / monitor.ScaleY;
        if (!_window.IsVisible) _window.Show();
        MonitorWorkArea.SetPhysicalPosition(_window, x, y);
        ClampAfterLayout();
        _window.Topmost = true;
    }

    private void ClampAfterLayout()
    {
        // v255：加载时的高度不含译文和朗读按钮。换行后再按当前锚点所在屏的工作区上移，不抢焦点。
        _window.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (!_window.IsVisible || !TryGetPhysicalBounds(out var rect)) return;
            var work = MonitorWorkArea.ForPoint(_lastAnchor).WorkPhysical;
            var x = Math.Clamp(rect.Left, work.X, Math.Max(work.X, work.X + work.Width - (rect.Right - rect.Left)));
            var y = Math.Clamp(rect.Top, work.Y, Math.Max(work.Y, work.Y + work.Height - (rect.Bottom - rect.Top)));
            if (x != rect.Left || y != rect.Top) MonitorWorkArea.SetPhysicalPosition(_window, x, y);
        });
    }

    private ScreenPoint InitialPosition(ScreenPoint anchor, ScreenRect? selection, MonitorWorkArea.Placement monitor)
    {
        var (x, y) = selection is { Height: > 0 } rect
            ? (rect.X, rect.Y + rect.Height + SelectionGapPixels)
            : (anchor.X + CursorGapPixels, anchor.Y + CursorGapPixels);

        // 选区和锚点已经是物理坐标。只换算卡片大小，工作区原点可能在虚拟屏幕的负半轴。
        var work = monitor.WorkPhysical;
        var width = (int)Math.Round(_window.Width * monitor.ScaleX);
        x = Math.Clamp(x, work.X, Math.Max(work.X, work.X + work.Width - width));
        var bottom = work.Y + work.Height;
        if (y + (int)Math.Round(EstimatedHeightDip * monitor.ScaleY) > bottom)
            y = bottom - (int)Math.Round(BottomReserveDip * monitor.ScaleY);
        return new ScreenPoint(x, Math.Max(work.Y, y));
    }

    private bool TryGetPhysicalBounds(out NativeMethods.RECT rect)
    {
        // Left/Top 是基于当前 DPI 的 DIP，跨屏后不能用来推回物理矩形。
        rect = default;
        var hwnd = new WindowInteropHelper(_window).Handle;
        return hwnd != IntPtr.Zero && NativeMethods.GetWindowRect(hwnd, out rect);
    }

    /// <summary>卡内划选由原文框自行处理，避免二次触发全局划词时把正在操作的卡片关闭。</summary>
    public bool OwnsWindow(long hwnd) => hwnd != 0 && new WindowInteropHelper(_window).Handle.ToInt64() == hwnd;

    /// <summary>仅在用户已激活本卡时把焦点还给来源。写回前仍需重新校验控件和选区。</summary>
    public bool ReturnFocusToSource(CapturedSelection source)
    {
        var hwnd = source.SourceWindowHandle;
        if (!source.CanWriteBack || UiaEditor.RootWindow((nint)hwnd) != hwnd
            || !string.Equals(ForegroundInfo.ProcessNameOf(hwnd), source.SourceProcessName, StringComparison.OrdinalIgnoreCase)
            || !OwnsWindow(NativeMethods.GetForegroundWindow())) return false;
        return NativeMethods.SetForegroundWindow((nint)hwnd);
    }

    public bool ContainsPhysical(ScreenPoint p) =>
        ContainsLanguageMenu(p) || _window.IsVisible && TryGetPhysicalBounds(out var rect)
        && p.X >= rect.Left && p.X <= rect.Right && p.Y >= rect.Top && p.Y <= rect.Bottom;

    /// <summary>当前可保存结果卡的物理左上角。加载、错误和临时提示态没有保存入口。</summary>
    public ScreenPoint? VisibleResultOrigin =>
        _saveButton.IsVisible && TryGetPhysicalBounds(out var rect) ? new ScreenPoint(rect.Left, rect.Top) : null;

    /// <summary>保存、收藏等动作的临时反馈。写入成功时保持隐藏。</summary>
    public void ShowNotice(string message)
    {
        Reset();
        _header.Visibility = Visibility.Collapsed;
        _reading.Reset("", message);
        ShowAt(_hasPosition ? _lastAnchor : WindowsSelectionCapture.CurrentCursorPoint(), _lastRect);
        _scroll.Margin = new Thickness(18, 15, 5, 15);
        _footer.Visibility = Visibility.Collapsed;
        _noticeTimer.Start();
    }

    public void Hide()
    {
        if (_window.IsVisible) _window.Hide();
        Reset();
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        Dismiss();
        e.Handled = true;
    }

    private void Dismiss()
    {
        Hide();
        Dismissed?.Invoke();
    }

    private void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        // 系统关闭命令和卡内关闭按钮采用相同语义。实际销毁仅在 Dispose 中发生。
        e.Cancel = true;
        Dismiss();
    }

    /// <summary>
    /// 词典块：音标一行，词性 + 释义若干行，最后是词形与考试标签。
    /// 义项最多展示 4 组、每组 6 条——完整词条能到十几条，全放会把卡片撑出屏幕，
    /// 而划词场景要的是「一眼看懂」。
    /// </summary>
    private void RenderDictionary(DictionaryEntry entry, string word)
    {
        var title = ResultCardVisuals.Paragraph(word, 19, 29);
        title.FontWeight = FontWeights.SemiBold;
        DictionaryPanel.Children.Add(title);
        if (!string.IsNullOrWhiteSpace(entry.Phonetic))
        {
            DictionaryPanel.Children.Add(new TextBlock
            {
                Text = entry.Phonetic,
                FontSize = 12,
                Margin = new Thickness(0, -2, 0, 6),
            }.Bind(TextBlock.ForegroundProperty, FtTheme.Keys.TextSecondary));
        }

        foreach (var sense in entry.Senses.Take(MaxSenses))
            DictionaryPanel.Children.Add(CreateSenseRow(sense));

        var details = DictionaryDetails(entry);
        if (details.Length == 0) return;
        DictionaryPanel.Children.Add(new TextBlock
        {
            Text = details,
            FontSize = 11,
            Margin = new Thickness(0, 4, 0, 0),
            TextWrapping = TextWrapping.Wrap,
        }.Bind(TextBlock.ForegroundProperty, FtTheme.Keys.TextMuted));
    }

    private static Grid CreateSenseRow(DictionarySense sense)
    {
        var row = new Grid { Margin = new Thickness(0, 0, 0, 4) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(38) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var pos = new TextBlock
        {
            Text = sense.PartOfSpeech.Length == 0 ? "·" : sense.PartOfSpeech,
            FontSize = 12,
            FontStyle = FontStyles.Italic,
            Margin = new Thickness(0, 2, 8, 0),
            VerticalAlignment = VerticalAlignment.Top,
        }.Bind(TextBlock.ForegroundProperty, FtTheme.Keys.Brand);
        var definitions = new TextBlock
        {
            Text = string.Join("；", sense.Definitions.Take(MaxDefinitionsPerSense)),
            FontSize = 13,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 20,
        }.Bind(TextBlock.ForegroundProperty, FtTheme.Keys.TextPrimary);
        Grid.SetColumn(definitions, 1);
        row.Children.Add(pos);
        row.Children.Add(definitions);
        return row;
    }

    private static string DictionaryDetails(DictionaryEntry entry)
    {
        var forms = entry.Forms.Count == 0 ? string.Empty : "变形 " + string.Join(" · ", entry.Forms.Take(MaxForms));
        if (entry.Tags.Count == 0) return forms;
        var tags = "词表 " + string.Join(" · ", entry.Tags);
        return forms.Length == 0 ? tags : forms + "    " + tags;
    }

    /// <summary>模型 · 耗时 · 缓存 · tokens，后面再跟上组合 provider 想说的那一句。</summary>
    internal static string StatusLine(TranslationResult result)
    {
        var line = $"{result.Model} · {result.ElapsedMs}ms{(result.FromCache ? " · 缓存" : "")}";
        if (result.Usage is { } usage) line += $" · {usage.TotalTokens} tokens";
        if (!string.IsNullOrWhiteSpace(result.Notice)) line += " · " + result.Notice;
        return line;
    }

    /// <summary>提前创建 HWND(样式与 DPI 缓存已应用)，让首次真正显示时立即出现。</summary>
    public void Prewarm() => _ = new WindowInteropHelper(_window).EnsureHandle();

    /// <summary>主题/强调色在设置里改掉后立即重刷。</summary>
    public void RefreshTheme() => FtTheme.Refresh();

    public void Dispose()
    {
        _noticeTimer.Stop();
        _copyTimer.Stop();
        _languages.IsOpen = false;
        _window.PreviewMouseDown -= Window_PreviewMouseDown;
        _window.Closing -= Window_Closing;
        _window.PreviewKeyDown -= Window_PreviewKeyDown;
        _window.Close();
    }
}
