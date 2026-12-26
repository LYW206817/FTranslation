using System.Windows;
using System.Windows.Automation;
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
public sealed class ResultCardWindow : IDisposable
{
    private const int SelectionGapPixels = 10;
    private const int CursorGapPixels = 20;
    private const int EstimatedHeightDip = 160;
    private const int BottomReserveDip = 180;
    private const int MaxSenses = 4;
    private const int MaxDefinitionsPerSense = 6;
    private const int MaxForms = 4;

    private readonly Window _window;
    private readonly Button _copyButton;
    private readonly Button _replaceButton;
    private readonly Button _insertButton;
    private readonly Button _saveButton;
    private readonly ReadAloudButton _readSource = new() { Margin = new Thickness(0, -3, 5, 0), VerticalAlignment = VerticalAlignment.Top };
    private readonly ReadAloudButton _readTarget = new() { Margin = new Thickness(0, -1, 5, 0), VerticalAlignment = VerticalAlignment.Top };
    private readonly Ellipse _spinner;
    private readonly ResultCardSource _header;
    private readonly DockPanel _footer;
    private readonly RotateTransform _spinnerRotate = new();
    private readonly DispatcherTimer _noticeTimer = new();
    private ScreenPoint _lastAnchor;
    private ScreenRect? _lastRect;
    private bool _hasPosition;

    private readonly TextBlock _targetBlock = new TextBlock
    {
        TextWrapping = TextWrapping.Wrap,
        FontSize = 14,
        LineHeight = 22,
    }.Bind(TextBlock.ForegroundProperty, FtTheme.Keys.TextPrimary);
    private readonly TextBlock _statusBlock = new TextBlock
    {
        FontSize = 11,
        VerticalAlignment = VerticalAlignment.Center,
        // 网关回落时会在这里多一句“这次用了你自己的 Key”，420 宽度下必须换行才不截断
        TextWrapping = TextWrapping.Wrap,
    }.Bind(TextBlock.ForegroundProperty, FtTheme.Keys.TextMuted);
    // 词典块替代译文行显示：两者同时出现时同一个词会重复一遍，卡片也过高。
    private readonly StackPanel _dictionaryPanel = new() { Visibility = Visibility.Collapsed };

    public event Action? CopyRequested;
    public event Action? ReplaceRequested;
    public event Action? InsertRequested;
    public event Action? SaveRequested;
    public event Action? Dismissed;

    public ResultCardWindow() : this(null) { }

    /// <summary>完整原文、译文分别朗读，两个按钮均不抢外部编辑器的焦点。</summary>
    public ResultCardWindow(WindowsReadAloud? readAloud)
    {
        _readSource.Connect(readAloud, "朗读原文");
        _readTarget.Connect(readAloud, "朗读译文");
        _spinner = CreateSpinner(_spinnerRotate);
        var ghost = FtTheme.Ghost();
        _copyButton = ActionButton("复制", FtTheme.Primary());
        _copyButton.Click += (_, _) => CopyRequested?.Invoke();
        _replaceButton = ActionButton("替换原文", ghost);
        _replaceButton.Click += (_, _) => ReplaceRequested?.Invoke();
        _insertButton = ActionButton("插入译文", ghost);
        _insertButton.Click += (_, _) => InsertRequested?.Invoke();
        // 保存 是付费闸门(设计 §4.4)：它始终可见，好让免费层
        // 知道会得到什么，由处理器决定是保存还是解释。
        _saveButton = ActionButton("保存", ghost);
        _saveButton.Click += (_, _) => SaveRequested?.Invoke();

        _header = CreateHeader();
        _footer = CreateFooter();
        _window = OverlayWindows.Create(CreateContent(), SizeToContent.Height);
        _window.Width = 420;
        _window.MinWidth = 280;
        _window.MaxWidth = 480;
        _window.PreviewKeyDown += Window_PreviewKeyDown;
        _window.Closing += Window_Closing;
        OverlayWindows.DismissOnEscape(_window, Dismiss);
        _noticeTimer.Tick += (_, _) =>
        {
            _noticeTimer.Stop();
            Hide();
            _copyButton.IsEnabled = true;
            _copyButton.Visibility = Visibility.Visible;
        };
    }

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

    private ResultCardSource CreateHeader()
    {
        var close = new Button
        {
            Content = "✕",
            Style = FtTheme.RoundGhost(),
            FontSize = 11,
            Width = 24,
            Height = 24,
            Padding = new Thickness(0),
        };
        close.Click += (_, _) => Dismiss();

        close.Margin = new Thickness(10, -4, -4, 0);
        return new ResultCardSource(_readSource, close, ClampAfterLayout);
    }

    private DockPanel CreateBody()
    {
        var body = new Grid();
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        body.Children.Add(_spinner);
        Grid.SetColumn(_spinner, 0);
        body.Children.Add(_targetBlock);
        Grid.SetColumn(_targetBlock, 1);

        // v143：长译文/多义项原来会被 MaxHeight 硬切掉，卡片还能长到屏幕外。
        // 正文与词典共用一个有上限的滚动区，头尾操作保持可见。
        var bodyScroll = new ScrollViewer
        {
            Content = new StackPanel { Children = { body, _dictionaryPanel } },
            MaxHeight = 300,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Focusable = false,
            Padding = new Thickness(0, 0, 6, 0),
        };
        return new DockPanel { Children = { _readTarget, bodyScroll } };
    }

    private DockPanel CreateFooter()
    {
        // 底部：操作 + token 消耗；方向已单独放头部，两者分开不互相挤宽度（v117）。
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        actions.Children.Add(_saveButton);
        actions.Children.Add(_insertButton);
        actions.Children.Add(_replaceButton);
        actions.Children.Add(_copyButton);
        var footer = new DockPanel { Margin = new Thickness(0, 14, 0, 0) };
        footer.Children.Add(actions);
        footer.Children.Add(_statusBlock);
        return footer;
    }

    private Border CreateContent()
    {
        DockPanel.SetDock(_header, Dock.Top);
        DockPanel.SetDock(_footer, Dock.Bottom);
        var content = new DockPanel { Children = { _header, _footer, CreateBody() } };

        var root = new Border
        {
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(18, 16, 18, 16),
            Child = content,
        }.Bind(Border.BackgroundProperty, FtTheme.Keys.Surface)
         .Bind(Border.BorderBrushProperty, FtTheme.Keys.HairStrong);
        root.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ButtonState == MouseButtonState.Pressed && _window is not null) _window.DragMove();
        };
        return root;
    }

    private static Button ActionButton(string text, Style style)
    {
        var button = new Button
        {
            Content = text,
            Style = style,
            Padding = new Thickness(13, 7, 13, 7),
            Margin = new Thickness(0, 0, 8, 0),
        };
        // 自定义模板没有可视化文本节点的默认名称，屏幕阅读器与 QA 探针都读不到按钮。
        AutomationProperties.SetName(button, text);
        return button;
    }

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

    private void PrepareContent()
    {
        ClearReadAloud();
        // v127：上一条提示的倒计时不能关掉新结果。加载与显示结果都要恢复提示态收起的按钮和间距。
        _noticeTimer.Stop();
        _copyButton.Visibility = Visibility.Visible;
        _dictionaryPanel.Visibility = Visibility.Collapsed;
        _targetBlock.Visibility = Visibility.Visible;
        _header.Margin = new Thickness(0, 0, 0, 8);
        _footer.Margin = new Thickness(0, 14, 0, 0);
    }

    private void ClearReadAloud()
    {
        _readSource.SetText(null);
        _readTarget.SetText(null);
    }

    public void ShowLoading(string previewText, CapturedSelection selection)
    {
        PrepareContent();
        _header.SetText(previewText, string.Empty);
        _targetBlock.Text = "正在翻译…";
        _targetBlock.SetResourceReference(TextBlock.ForegroundProperty, FtTheme.Keys.TextSecondary);
        _statusBlock.Text = string.Empty;
        _replaceButton.Visibility = Visibility.Collapsed;
        _insertButton.Visibility = Visibility.Collapsed;
        _saveButton.Visibility = Visibility.Collapsed;
        _copyButton.IsEnabled = false;
        StartSpinner();
        ShowAt(selection.Anchor, selection.Rects.Count > 0 ? selection.Rects[0] : null);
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
    public void ShowWriteBackFailure(TranslationResult result, CapturedSelection selection, string? direction, string message)
    {
        ShowResult(result, selection, direction, writeBackEnabled: false);
        _statusBlock.Text = message;
        ClampAfterLayout();
    }

    public void ShowResult(TranslationResult result, CapturedSelection selection, string? direction, bool writeBackEnabled)
    {
        PrepareContent();
        StopSpinner();
        // 翻译失败时，绝不能为红色错误文字提供「复制」
        _copyButton.IsEnabled = result.Succeeded;
        _saveButton.Content = "保存";
        _saveButton.IsEnabled = true;
        _saveButton.Visibility = result.Succeeded ? Visibility.Visible : Visibility.Collapsed;
        _header.SetText(result.RequestText, result.Succeeded ? direction ?? string.Empty : string.Empty);
        if (result.Succeeded)
        {
            // 折叠和滚动只改变可见范围，朗读始终使用完整文本和译文摘要。
            _readSource.SetText(result.RequestText);
            _readTarget.SetText(result.TranslatedText, result.TargetLanguage);
            _targetBlock.SetResourceReference(TextBlock.ForegroundProperty, FtTheme.Keys.TextPrimary);
            if (result.Dictionary is { Senses.Count: > 0 } dictionary)
            {
                RenderDictionary(dictionary);
                _dictionaryPanel.Visibility = Visibility.Visible;
                _targetBlock.Visibility = Visibility.Collapsed;
            }
            else
            {
                _targetBlock.Text = result.TranslatedText;
            }
            _statusBlock.Text = StatusLine(result);
            SetWriteBackActions(selection, writeBackEnabled);
        }
        else
        {
            _targetBlock.SetResourceReference(TextBlock.ForegroundProperty, FtTheme.Keys.Danger);
            _targetBlock.Text = result.Error?.Message ?? "翻译失败";
            _statusBlock.Text = string.Empty;
            _replaceButton.Visibility = Visibility.Collapsed;
            _insertButton.Visibility = Visibility.Collapsed;
        }
        if (!_window.IsVisible) ShowAt(selection.Anchor, selection.Rects.Count > 0 ? selection.Rects[0] : null);
        else ClampAfterLayout();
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
        _window.MaxHeight = monitor.Height * 0.6;
        // 给译文和底部操作保留空间，低分辨率屏幕上两个文本区各自滚动。
        _header.LimitExpansion(_window.MaxHeight - 200);
        var (x, y) = InitialPosition(anchor, selectionRect, monitor);

        _lastAnchor = anchor;
        _lastRect = selectionRect;
        _hasPosition = true;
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
            var bottomOverflow = rect.Bottom - (work.Y + work.Height);
            if (bottomOverflow <= 0) return;
            MonitorWorkArea.SetPhysicalPosition(_window, rect.Left, Math.Max(work.Y, rect.Top - bottomOverflow));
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
        _window.IsVisible && TryGetPhysicalBounds(out var rect)
        && p.X >= rect.Left && p.X <= rect.Right && p.Y >= rect.Top && p.Y <= rect.Bottom;

    /// <summary>当前可保存结果卡的物理左上角。加载、错误和临时提示态没有保存入口。</summary>
    public ScreenPoint? VisibleResultOrigin =>
        _saveButton.IsVisible && TryGetPhysicalBounds(out var rect) ? new ScreenPoint(rect.Left, rect.Top) : null;

    /// <summary>非模态的短暂提示，取代托盘流程里所有 MessageBox——
    /// 单 UI 线程上的模态对话框会冻结整个应用的工具栏/卡片事件。</summary>
    public void ShowNotice(string message) => ShowNotice(message, TimeSpan.FromSeconds(2.5));

    public void ShowWriteBackSuccess(bool replaced) =>
        ShowNotice((replaced ? "已替换" : "已插入") + "（可在原应用 Ctrl+Z 撤销）", TimeSpan.FromSeconds(1.2));

    private void ShowNotice(string message, TimeSpan duration)
    {
        ClearReadAloud();
        StopSpinner();
        // 提示卡只留一行字：清空源片段后还把 header/footer 的外边距收掉，
        // 否则空出来的那两段间距会让卡片看起来莫名很高。
        _header.SetText(string.Empty, string.Empty);
        _header.Margin = new Thickness(0);
        _footer.Margin = new Thickness(0);
        _dictionaryPanel.Visibility = Visibility.Collapsed;
        _targetBlock.Visibility = Visibility.Visible;
        _targetBlock.SetResourceReference(TextBlock.ForegroundProperty, FtTheme.Keys.Notice);
        _targetBlock.Text = message;
        _statusBlock.Text = string.Empty;
        _copyButton.IsEnabled = false;
        _copyButton.Visibility = Visibility.Collapsed;
        _replaceButton.Visibility = Visibility.Collapsed;
        _insertButton.Visibility = Visibility.Collapsed;
        _saveButton.Visibility = Visibility.Collapsed;
        // 提示应沿用上一次划词位置。
        if (!_window.IsVisible)
            ShowAt(_hasPosition ? _lastAnchor : WindowsSelectionCapture.CurrentCursorPoint(), _lastRect);
        _noticeTimer.Stop();
        _noticeTimer.Interval = duration;
        _noticeTimer.Start();
    }

    public void Hide()
    {
        _noticeTimer.Stop();
        StopSpinner();
        if (_window.IsVisible) _window.Hide();
        _header.SetText(string.Empty, string.Empty);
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
    private void RenderDictionary(DictionaryEntry entry)
    {
        _dictionaryPanel.Children.Clear();
        if (!string.IsNullOrWhiteSpace(entry.Phonetic))
        {
            _dictionaryPanel.Children.Add(new TextBlock
            {
                Text = entry.Phonetic,
                FontSize = 12,
                Margin = new Thickness(0, -2, 0, 6),
            }.Bind(TextBlock.ForegroundProperty, FtTheme.Keys.TextSecondary));
        }

        foreach (var sense in entry.Senses.Take(MaxSenses))
            _dictionaryPanel.Children.Add(CreateSenseRow(sense));

        var details = DictionaryDetails(entry);
        if (details.Length == 0) return;
        _dictionaryPanel.Children.Add(new TextBlock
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
        _window.Closing -= Window_Closing;
        _window.PreviewKeyDown -= Window_PreviewKeyDown;
        _window.Close();
    }
}
