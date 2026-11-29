using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using FastTranslation.Core;
using FastTranslation.Core.Speech;
using FastTranslation.Platform.Windows;

namespace FastTranslation.App.Speech;

/// <summary>
/// 语音字幕浮窗。视图层展示字幕和状态，并把会话操作回传给 App。
/// 会话状态与采集全部在 App/SpeechTranslationCoordinator，窗口不持有会话。
/// </summary>
public sealed partial class SpeechWindow : Window
{
    private const double BottomInset = 80;

    private readonly ObservableCollection<SpeechLineRow> _lines = new();
    private readonly DispatcherTimer _timer;
    private (SpeechLineRow Original, SpeechLineRow Updated)? _pendingLine;
    private int _maxSentences;
    private DateTimeOffset _startedAt = DateTimeOffset.Now;
    private TimeSpan _countedElapsed;
    private long _countedUsageChars;
    private long _sessionUsageChars;
    private int _sentenceIdOffset;
    private bool _running;
    private bool _paused;

    /// <summary>把已选中的字幕文本和屏幕物理坐标交给应用工具条。</summary>
    public event Action<string, ScreenPoint>? SelectionRequested;

    /// <summary>用户点了「结束」；会话收尾在 App。</summary>
    public event Action? StopRequested;

    /// <summary>用户点了「暂停」。暂停是真的结束这条 WS 会话（口径见 App.OnSpeechPauseRequested），
    /// 本子窗只留字幕与累计值。</summary>
    public event Action? PauseRequested;

    /// <summary>用户点了「继续」；App 重新预检额度并开一条会话，成功后回来调 <see cref="ResumeSession"/>。</summary>
    public event Action? ResumeRequested;

    /// <summary>用户点了「重新开始」；App 预检并建立新会话。</summary>
    public event Action? RestartRequested;

    /// <summary>是否停在「已暂停」态：热键/托盘在这期间按「语音翻译」要接上继续，而不是当全新会话。</summary>
    public bool IsPaused => _paused;

    public SpeechWindow()
    {
        InitializeComponent();
        LineList.ItemsSource = _lines;
        _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += (_, _) => UpdateElapsed();
    }

    /// <summary>准备新会话时先显示浮窗，并保留上轮字幕直到连接成功。</summary>
    public void PrepareSession()
    {
        LiveDot.Fill = (Brush)FindResource("TextMutedBrush");
        StateText.Text = "正在准备语音会话…";
        SetStopButtonRunning(false);
        PauseButton.IsEnabled = false;
        RestartButton.IsEnabled = false;
        if (!IsVisible) ShowWithoutActivation();
    }

    /// <summary>预检未通过时恢复上轮操作，保留字幕与暂停累计值。</summary>
    public void ReportPreparationFailure(string error)
    {
        StateText.Text = error;
        PauseButton.IsEnabled = _paused;
        RestartButton.IsEnabled = !_paused;
        RestartButton.Visibility = _paused ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>开始全新的一轮会话：字幕、计时、用量全部归零，亮状态点。</summary>
    public void BeginSession()
    {
        ClearLines();
        _sentenceIdOffset = 0;
        _countedElapsed = TimeSpan.Zero;
        _countedUsageChars = 0;
        UsageText.Text = "";
        StartCounting();
    }

    /// <summary>从「已暂停」接回采集：字幕与累计的时长/用量都保留，只有本轮会话从零开始计。</summary>
    public void ResumeSession()
    {
        // 继续会建立新连接，句子编号从头开始。给新行加偏移，避免覆盖暂停前保留的字幕。
        _sentenceIdOffset = _lines.Count == 0 ? 0 : _lines.Max(row => row.SentenceId);
        StartCounting();
    }

    private void StartCounting()
    {
        _running = true;
        _paused = false;
        _sessionUsageChars = 0;
        _startedAt = DateTimeOffset.Now;
        LiveDot.Fill = (Brush)FindResource("BrandBrush");
        StateText.Text = "语音翻译 · 采集中";
        SetStopButtonRunning(true);
        PauseButton.Content = "暂停";
        PauseButton.IsEnabled = true;
        RestartButton.Visibility = Visibility.Collapsed;
        _timer.Start();
        UpdateElapsed();
        if (!IsVisible) ShowWithoutActivation();
    }

    /// <summary>暂停：停表、灰点、本轮时长与用量并进累计值，按钮换成「继续」。</summary>
    public void PauseSession()
    {
        CommitCounters();
        _running = false;
        _paused = true;
        _timer.Stop();
        LiveDot.Fill = (Brush)FindResource("TextMutedBrush");
        StateText.Text = $"已暂停，字幕保留；点「继续」重开一轮采集（每轮最少按 {SpeechQuotaGate.MinBilledSeconds} 秒计费）";
        PauseButton.Content = "继续";
        // 暂停态没有会话可「结束」，那颗按钮回到关闭的语义；要接着讲是点「继续」
        SetStopButtonRunning(false);
        UpdateElapsed();
    }

    /// <summary>
    /// v110: 截图结束后把临时收起的浮窗放回来，但不抢焦点。Show() 默认会激活窗口，
    /// 用户刚被截图遮罩夺走焦点，再被浮窗抢一次会打断他回到原应用的操作。
    /// </summary>
    public void ShowWithoutActivation()
    {
        var interop = new WindowInteropHelper(this);
        if (interop.Handle == IntPtr.Zero)
        {
            interop.EnsureHandle();
            PlaceAtBottom();
        }
        var previous = ShowActivated;
        ShowActivated = false;
        Show();
        ShowActivated = previous;
    }

    /// <summary>会话真的结束（正常或失败）：停计时、灰状态点、可再点一次关闭窗口。暂停不走这里。</summary>
    public void EndSession(string? error, int dropped = 0)
    {
        CommitCounters();
        _running = false;
        _paused = false;
        _timer.Stop();
        LiveDot.Fill = (Brush)FindResource("TextMutedBrush");
        // 被丢弃的句子必须说出来：否则用户只看到字幕少了几个词，以为模型漏译
        StateText.Text = !string.IsNullOrEmpty(error)
            ? error
            : dropped > 0
                ? $"已结束（{dropped} 句因处理不过来被丢弃）"
                : "已结束";
        SetStopButtonRunning(false);
        PauseButton.IsEnabled = false;
        PauseButton.Content = "暂停";
        RestartButton.Visibility = Visibility.Visible;
        RestartButton.IsEnabled = true;
        UsageText.Text = "";
        UpdateElapsed();
    }

    // 每暂停/结束一次就是一条新的 WS 会话，服务端 usage 从 0 重计：累计值必须由窗口自己保住，
    // 否则点「继续」后「已用 N 字符」和计时会掉回小数字
    private void CommitCounters()
    {
        if (_running) _countedElapsed += DateTimeOffset.Now - _startedAt;
        _countedUsageChars += _sessionUsageChars;
        _sessionUsageChars = 0;
    }

    /// <summary>字幕行写入（新增或按 SentenceId 原地刷新），并裁到 MaxSentences 行。</summary>
    public void ShowLine(SpeechTranscriptLine line, bool showSource, int maxSentences)
    {
        line = line with { SentenceId = line.SentenceId + _sentenceIdOffset };
        _maxSentences = maxSentences;
        var selected = SelectedCaption();
        FlushPendingLine(selected);
        var index = FindLine(line.SentenceId);
        var row = SpeechLineRow.From(line, showSource);
        var follow = selected is null && LineScroll.VerticalOffset >= LineScroll.ScrollableHeight - 1;
        if (index < 0)
        {
            _lines.Add(row);
        }
        else if (ReferenceEquals(_lines[index], selected))
        {
            // v213：草稿改写可能重建承载字幕的控件，选区也会一起消失。等选完再换上最新一版。
            _pendingLine = (_lines[index], row);
        }
        else
        {
            _lines[index] = row;
        }
        TrimLines(selected);
        // 翻看旧字幕或正在拖选时，新字幕不能把指针下的内容卷走。
        if (follow) LineScroll.ScrollToEnd();
    }

    /// <summary>本轮会话的累计用量（服务端按会话累计上报），显示的是窗口生命周期内的总用量。</summary>
    public void SetUsage(long chars)
    {
        _sessionUsageChars = chars;
        var total = _countedUsageChars + _sessionUsageChars;
        UsageText.Text = total > 0 ? $"已用 {total} 字符" : "";
    }

    private int FindLine(int sentenceId)
    {
        for (var i = 0; i < _lines.Count; i++)
        {
            if (_lines[i].SentenceId == sentenceId) return i;
        }
        return -1;
    }

    private void UpdateElapsed()
    {
        // 暂停态要显示冻住的累计时长（用户才看得出这段还没讲完的部分仍在计数），真结束才清空
        var shown = _running ? _countedElapsed + (DateTimeOffset.Now - _startedAt) : _countedElapsed;
        ElapsedText.Text = _running || _paused ? shown.ToString(@"mm\:ss") : "";
    }

    private void PlaceAtBottom()
    {
        // v213：ContentRendered 已经露出了默认位置的一帧。先创建隐藏句柄，按声明尺寸和目标屏 DPI 定位，
        // 首帧就会出现在底部。截图时临时隐藏再显示会沿用同一窗口，用户手动拖动的位置也就能保留。
        var monitor = MonitorWorkArea.ForPoint(WindowsSelectionCapture.CurrentCursorPoint());
        var widthPx = Width * monitor.ScaleX;
        var heightPx = (Height + BottomInset) * monitor.ScaleY;
        var x = monitor.WorkPhysical.X + (int)Math.Max(0, (monitor.WorkPhysical.Width - widthPx) / 2);
        var y = monitor.WorkPhysical.Y + Math.Max(0, monitor.WorkPhysical.Height - (int)heightPx);
        MonitorWorkArea.SetPhysicalPosition(this, x, y);
    }

    private SpeechLineRow? SelectedCaption() =>
        Keyboard.FocusedElement is TextBox { DataContext: SpeechLineRow row } caption
        && (caption.SelectionLength > 0 || caption.IsMouseCaptureWithin)
            ? row
            : null;

    private void FlushPendingLine(SpeechLineRow? selected)
    {
        if (_pendingLine is not { } pending || ReferenceEquals(pending.Original, selected)) return;
        _pendingLine = null;
        var index = FindLine(pending.Original.SentenceId);
        if (index >= 0 && ReferenceEquals(_lines[index], pending.Original)) _lines[index] = pending.Updated;
    }

    private void TrimLines(SpeechLineRow? selected)
    {
        while (_lines.Count > _maxSentences)
        {
            if (!ReferenceEquals(_lines[0], selected))
            {
                _lines.RemoveAt(0);
                continue;
            }

            // 选中最旧一行时临时多留这一行，既保住选区，也保留最近的完整字幕。
            if (_lines.Count - 1 <= _maxSentences) break;
            _lines.RemoveAt(1);
        }
    }

    private void Caption_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is TextBox caption) RequestSelection(caption, e.GetPosition(caption));
        RefreshAfterSelection();
    }

    private void Caption_KeyUp(object sender, KeyEventArgs e)
    {
        if (sender is not TextBox caption) return;
        var modifiers = Keyboard.Modifiers;
        var extendsSelection = modifiers.HasFlag(ModifierKeys.Shift)
            && e.Key is Key.Left or Key.Right or Key.Up or Key.Down or Key.Home or Key.End or Key.PageUp or Key.PageDown;
        if (!extendsSelection && !(e.Key == Key.A && modifiers.HasFlag(ModifierKeys.Control))) return;
        var caret = caption.GetRectFromCharacterIndex(caption.CaretIndex);
        RequestSelection(caption, caret.IsEmpty ? new Point(0, caption.ActualHeight) : caret.BottomLeft);
    }

    private void RequestSelection(TextBox caption, Point position)
    {
        var text = caption.SelectedText.Trim();
        if (text.Length == 0) return;
        var anchor = caption.PointToScreen(position);
        SelectionRequested?.Invoke(text, new ScreenPoint((int)anchor.X, (int)anchor.Y));
    }

    private void Caption_SelectionChanged(object sender, RoutedEventArgs e)
    {
        if (sender is TextBox { SelectionLength: 0 }) RefreshAfterSelection();
    }

    private void Caption_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e) => RefreshAfterSelection();

    private void RefreshAfterSelection()
    {
        if (_pendingLine is null && _lines.Count <= _maxSentences) return;
        // 焦点或捕获还在输入事件内交接，等事件返回之后再更新控件树。
        Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            var selected = SelectedCaption();
            FlushPendingLine(selected);
            TrimLines(selected);
        });
    }

    private void ClearLines()
    {
        _pendingLine = null;
        _lines.Clear();
    }

    // 头部拖动：无边框窗口的标题栏就是这一行
    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed) DragMove();
    }

    private void Stop_Click(object sender, RoutedEventArgs e)
    {
        if (_running) StopRequested?.Invoke();
        else Close();
    }

    // 状态翻转不在这里做：暂停/继续都会真的结束或重开 WS 会话，只有 App 那边成功了才改显示，
    // 免得重开被额度拒绝时窗口已经写成「采集中」却在骗人
    private void Pause_Click(object sender, RoutedEventArgs e)
    {
        if (_paused) ResumeRequested?.Invoke();
        else if (_running) PauseRequested?.Invoke();
    }

    private void Restart_Click(object sender, RoutedEventArgs e) => RestartRequested?.Invoke();

    private void SetStopButtonRunning(bool running)
    {
        StopButton.Content = running ? "结束" : "关闭";
        StopButton.Style = (Style)FindResource(running ? "PrimaryButton" : typeof(Button));
    }

    // 只清显示，不动字幕服务的记账；无需绕回 App，事件本来就是空订阅
    private void Clear_Click(object sender, RoutedEventArgs e) => ClearLines();

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    /// <summary>字幕行的展示形状：非终稿半透明，原文可选显示，终稿无译文时标「未翻译」。</summary>
    public sealed record SpeechLineRow(
        int SentenceId, string Source, string Target, bool ShowSource, bool IsFinal, bool IsUntranslated)
    {
        public static SpeechLineRow From(SpeechTranscriptLine line, bool showSource) =>
            new(line.SentenceId, line.Source, line.Target, showSource, line.IsFinal, line.IsUntranslated);

        public Visibility SourceVisibility => ShowSource && Source.Length > 0
            ? Visibility.Visible
            : Visibility.Collapsed;

        public Visibility TargetVisibility => string.IsNullOrWhiteSpace(Target)
            ? Visibility.Collapsed
            : Visibility.Visible;

        public Visibility UntranslatedVisibility => IsUntranslated ? Visibility.Visible : Visibility.Collapsed;

        public double FinalOpacity => IsFinal ? 1.0 : 0.55;
    }
}
