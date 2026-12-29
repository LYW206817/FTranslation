using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using FastTranslation.Core;
using FastTranslation.Core.Speech;
using SpeechMode = FastTranslation.Core.Speech.SpeechMode;
using FastTranslation.Platform.Windows;

namespace FastTranslation.App.Speech;

/// <summary>
/// 语音字幕浮窗。视图层展示字幕和状态，并把会话操作回传给 App。
/// 会话状态与采集全部在 App/SpeechTranslationCoordinator，窗口不持有会话。
/// </summary>
public sealed partial class SpeechWindow : Window
{
    private readonly ObservableCollection<SpeechLineRow> _lines = new();
    private readonly DispatcherTimer _timer;
    private (SpeechLineRow Original, SpeechLineRow Updated)? _pendingLine;
    private int _maxSentences;
    private DateTimeOffset _startedAt = DateTimeOffset.Now;
    private TimeSpan _countedElapsed;
    private long _countedUsageChars;
    private long _sessionUsageChars;
    private long _committedSessionChars;
    private int _sentenceIdOffset;
    private int _clearedThrough = -1;
    private CaptionStart _lastEnd;
    private CaptionStart _clearedEnd;
    private (CaptionStart Cut, SpeechTranscriptLine Line)? _afterClear;
    private int _lastId = -1;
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

    /// <summary>翻译目标随本轮会话固定，暂停后继续仍用原目标。</summary>
    public SpeechMode Mode { get; private set; }
    internal string ModeName => Mode == SpeechMode.Standard ? "标准翻译" : "实时同传";
    public string LiveTargetLanguage { get; private set; } = LanguageCatalog.ChineseCode;

    public SpeechWindow()
    {
        InitializeComponent();
        LineList.ItemsSource = _lines;
        _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += (_, _) =>
        {
            UpdateElapsed();
            UpdateLiveProgress();
        };
        InitializeLayout();
    }

    /// <summary>准备新会话时先显示浮窗，并保留上轮字幕直到连接成功。</summary>
    public void PrepareSession(SpeechMode mode, string liveTargetLanguage)
    {
        Mode = mode;
        FitContent();
        LiveTargetLanguage = liveTargetLanguage;
        LiveDot.Fill = (Brush)FindResource("TextMutedBrush");
        StateText.Text = $"正在连接{ModeName}…";
        SetStopButtonRunning(false);
        PauseButton.IsEnabled = false;
        RestartButton.IsEnabled = false;
        RefreshView();
        if (!IsVisible) ShowWithoutActivation();
    }

    /// <summary>预检未通过时恢复上轮操作，保留字幕与暂停累计值。</summary>
    public void ReportPreparationFailure(string error)
    {
        StateText.Text = error;
        PauseButton.IsEnabled = _paused;
        RestartButton.IsEnabled = !_paused;
        RestartButton.Visibility = _paused ? Visibility.Collapsed : Visibility.Visible;
        RefreshView();
    }

    /// <summary>开始全新的一轮会话：字幕、计时、用量全部归零，亮状态点。</summary>
    public void BeginSession()
    {
        _lastId = -1;
        ClearLines();
        _awaitingFirstLiveCaption = Mode == SpeechMode.Live;
        _sentenceIdOffset = 0;
        _countedElapsed = TimeSpan.Zero;
        _countedUsageChars = 0;
        UsageText.Text = "";
        StartCounting();
    }

    /// <summary>从「已暂停」接回采集：字幕与累计的时长/用量都保留，只有本轮会话从零开始计。</summary>
    public void ResumeSession()
    {
        // v222：从 0 起的第一句也必须排在暂停前的末句之后。清空过显示时仍保留编号边界。
        _sentenceIdOffset = _lastId + 1;
        ResetResumeHints();
        StartCounting();
    }

    private void StartCounting()
    {
        _running = true;
        _paused = false;
        _sessionUsageChars = 0;
        _startedAt = DateTimeOffset.Now;
        LiveDot.Fill = (Brush)FindResource("BrandBrush");
        StateText.Text = $"{ModeName} · 译为{LanguageCatalog.LiveTranslationTargets[LiveTargetLanguage]} · 采集中";
        SetStopButtonRunning(true);
        PauseButton.Content = "暂停";
        PauseButton.IsEnabled = true;
        RestartButton.Visibility = Visibility.Collapsed;
        _timer.Start();
        if (_pagedCaption is not null) FollowLiveCaption();
        UpdateElapsed();
        RefreshView();
        if (!IsVisible) ShowWithoutActivation();
    }

    /// <summary>暂停：停表、灰点、本轮时长与用量并进累计值，按钮换成「继续」。</summary>
    public void PauseSession()
    {
        CommitCounters();
        ResetLivePreview();
        _running = false;
        _paused = true;
        _awaitingFirstLiveCaption = false;
        ResetLiveReading();
        _pageTimer.Stop();
        _timer.Stop();
        LiveDot.Fill = (Brush)FindResource("TextMutedBrush");
        StateText.Text = Mode == SpeechMode.Live
            ? LivePausedText
            : $"已暂停，字幕保留；点「继续」重开一轮采集（每轮最少按 {SpeechQuotaGate.MinBilledSeconds} 秒计费）";
        PauseButton.Content = "继续";
        // 暂停态没有会话可「结束」，那颗按钮回到关闭的语义；要接着讲是点「继续」
        SetStopButtonRunning(false);
        UpdateElapsed();
        RefreshView();
    }

    /// <summary>
    /// v110: 截图结束后把临时收起的浮窗放回来，但不抢焦点。Show() 默认会激活窗口，
    /// 用户刚被截图遮罩夺走焦点，再被浮窗抢一次会打断他回到原应用的操作。
    /// </summary>
    public void ShowWithoutActivation()
    {
        var interop = new WindowInteropHelper(this);
        if (interop.Handle == IntPtr.Zero) PlaceAtBottom(interop);
        var previous = ShowActivated;
        ShowActivated = false;
        Show();
        ShowActivated = previous;
    }

    internal const string AwaitingTailText = "正在收尾…";

    /// <summary>停止采集并保留字幕，标准模式可先等待尾句确认。暂停不走这里。</summary>
    public void EndSession(string? error, bool awaitingTail = false)
    {
        CommitCounters();
        ResetLivePreview();
        _running = false;
        _paused = false;
        _timer.Stop();
        LiveDot.Fill = (Brush)FindResource("TextMutedBrush");
        StateText.Text = string.IsNullOrEmpty(error) ? (awaitingTail ? AwaitingTailText : "已结束") : error;
        SetStopButtonRunning(false);
        PauseButton.IsEnabled = false;
        PauseButton.Content = "暂停";
        RestartButton.Visibility = Visibility.Visible;
        RestartButton.IsEnabled = true;
        UsageText.Text = "";
        UpdateElapsed();
        RefreshView();
    }

    // 每暂停/结束一次就是一条新的 WS 会话，服务端 usage 从 0 重计：累计值必须由窗口自己保住，
    // 否则点「继续」后「已用 N 字符」和计时会掉回小数字
    private void CommitCounters()
    {
        if (_running) _countedElapsed += DateTimeOffset.Now - _startedAt;
        _countedUsageChars += _sessionUsageChars;
        _committedSessionChars = _sessionUsageChars;
        _sessionUsageChars = 0;
    }

    /// <summary>字幕行写入（新增或按 SentenceId 原地刷新），并裁到 MaxSentences 行。</summary>
    public void ShowLine(SpeechTranscriptLine line, int maxSentences)
    {
        line = line with { SentenceId = line.SentenceId + _sentenceIdOffset };
        if (line.SentenceId < _clearedThrough) return;
        var cut = default(CaptionStart);
        if (line.SentenceId == _clearedThrough && !TryLocateAfterClear(line, out cut)) return;
        if (line.SentenceId >= _lastId)
        {
            _lastId = line.SentenceId;
            _lastEnd = ContentPosition(line, new(line.Source.Length, line.Target.Length));
        }
        _maxSentences = maxSentences;
        var selected = SelectedCaption();
        FlushPendingLine(selected);
        var index = FindLine(line.SentenceId);
        var row = new SpeechLineRow(line, cut);
        // 收尾补帧不重建内容相同的历史项，避免正在划选的字幕丢失焦点。
        if (index >= 0 && _lines[index] == row) return;
        var follow = selected is null && LineScroll.VerticalOffset >= LineScroll.ScrollableHeight - 1;
        if (index < 0)
        {
            // 译文和修订帧可能晚到，全文按识别编号排，电影字幕始终以最新一行为准。
            var insert = _lines.Count;
            while (insert > 0 && _lines[insert - 1].SentenceId > row.SentenceId) insert--;
            _lines.Insert(insert, row);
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
        if (follow && !IsMovie) LineScroll.ScrollToEnd();
        RefreshView();
    }

    /// <summary>本轮会话的累计用量（服务端按会话累计上报），显示的是窗口生命周期内的总用量。</summary>
    public void SetUsage(long chars)
    {
        _sessionUsageChars = chars;
        var total = _countedUsageChars + _sessionUsageChars;
        UsageText.Text = total > 0 ? $"已用 {total} 字符" : "";
    }

    internal void CompleteSessionUsage(long chars)
    {
        // 暂停或结束以后才收到最终用量；只补未计入窗口的差额，不重复加整轮。
        if (_running) return;
        _countedUsageChars += Math.Max(0, chars - _committedSessionChars);
        _committedSessionChars = Math.Max(chars, _committedSessionChars);
        UsageText.Text = $"已用 {_countedUsageChars} 字符";
    }

    internal void ConfirmTail()
    {
        StateText.Text = "已结束";
        RefreshView();
    }

    internal void ReportIncompleteTail()
    {
        StateText.Text = _paused ? "已暂停 · 最后一句可能不完整" : "未收到尾句确认 · 最后一句可能不完整";
        RefreshView();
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

    private void RefreshView()
    {
        var current = _lines.LastOrDefault();
        if (IsMovie && SelectedCaption() is null)
        {
            var previous = MoviePanel.DataContext as SpeechLineRow;
            var display = current;
            if (Mode == SpeechMode.Standard && current is not null)
                display = StandardDisplay(current, previous);
            else if (Mode == SpeechMode.Live)
                display = CurrentLiveCaption(current, previous);
            PresentMovieCaption(display);
        }

        UpdateEmptyHint(IsMovie ? MoviePanel.DataContext is null : current is null);
        PauseButton.Visibility = RestartButton.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
        UpdateControls();
    }

    private SpeechLineRow LiveDisplayWhileWaiting(SpeechLineRow current, SpeechLineRow? previous)
    {
        // 下一句的原文可能早于上一句的译文到达。等待时仍接收迟到的成对更新，
        // 但不能倒退到已读过的旧句，也不能跨过暂停或清空边界。
        var minimum = Math.Max(_liveStreamStart, Math.Max(_sentenceIdOffset, previous?.SentenceId ?? -1));
        for (var i = _lines.Count - 2; i >= 0; i--)
        {
            var candidate = _lines[i];
            if (candidate.SentenceId < minimum) break;
            if (candidate.MovieTargetVisibility == Visibility.Visible) return candidate;
        }
        return previous is { MovieTargetVisibility: Visibility.Visible } ? previous : current;
    }

    private static SpeechLineRow? SelectedCaption()
    {
        if (Keyboard.FocusedElement is not TextBox caption
            || caption.SelectionLength == 0 && !caption.IsMouseCaptureWithin) return null;
        // 全文的文字框绑定的是分组，划选时仍要冻结所属的整条发言，不能让下一片重建选区。
        return caption.DataContext as SpeechLineRow ?? caption.Tag as SpeechLineRow;
    }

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
        // 静态样句的 TextBox 赋值也会触发选区变化。没有会话行时不能再用空状态盖住样句。
        if (_lines.Count == 0) return;
        if (!IsMovie && _pendingLine is null && _lines.Count <= _maxSentences) return;
        // 焦点或捕获还在输入事件内交接，等事件返回之后再更新控件树。
        Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            var selected = SelectedCaption();
            FlushPendingLine(selected);
            TrimLines(selected);
            RefreshView();
        });
    }

    private bool TryLocateAfterClear(SpeechTranscriptLine line, out CaptionStart cut)
    {
        // v225：连续发言的后续片段编号不变。两侧都跨过清空位置后，全文从第一个新片开始。
        cut = line.Cue;
        if (cut == default) return false;
        if (_afterClear is { } previous)
        {
            if (previous.Cut.Relocate(previous.Line, line.Source, line.Target) is not { } moved
                || moved.Source > line.Cue.Source || moved.Target > line.Cue.Target) return false;
            cut = moved;
        }
        else
        {
            var content = ContentPosition(line, cut);
            if (content.Source < _clearedEnd.Source || content.Target < _clearedEnd.Target) return false;
        }
        _afterClear = (cut, line);
        return true;
    }

    private static CaptionStart ContentPosition(SpeechTranscriptLine line, CaptionStart position)
    {
        // 另一侧终稿补到后才可能加入展示换行。比较清空位置时两侧均按正文计数，防止差一字回显。
        if (!line.IsAfterGap) return position;
        return new(position.Source - line.Source.AsSpan(0, position.Source).Count('\n'),
            position.Target - line.Target.AsSpan(0, position.Target).Count('\n'));
    }

    private void ClearLines()
    {
        _awaitingFirstLiveCaption = false;
        // v222：清空只清显示，识别和翻译仍在运行；晚到的草稿、回填不能把刚清掉的行重新插回来。
        _clearedThrough = _lastId;
        _clearedEnd = _lastEnd;
        _afterClear = null;
        _pendingLine = null;
        _presentedStandard = null;
        ResetResumeHints();
        ResetLiveReading();
        ResetPages();
        _lines.Clear();
        PresentMovieCaption(null);
        LineScroll.ScrollToHome();
        RefreshView();
    }

    private void Stop_Click(object sender, RoutedEventArgs e)
    {
        if (_running) StopRequested?.Invoke();
        else Close();
    }

    // 状态翻转不在这里做：暂停/继续都会真的结束或重开 WS 会话，只有 App 那边成功了才改显示，
    // 免得重开被额度拒绝时窗口已经写成「采集中」却在骗人
    private void Pause_Click(object sender, RoutedEventArgs e) => TogglePause();

    internal void TogglePause()
    {
        if (!PauseButton.IsEnabled) return;
        if (_paused) ResumeRequested?.Invoke();
        else if (_running) PauseRequested?.Invoke();
    }

    // 主页上的「结束」即使在暂停中也结束整条记录；浮窗原有的「关闭」行为保留。
    internal void RequestFinish()
    {
        if (_running || _paused) StopRequested?.Invoke();
    }

    private void Restart_Click(object sender, RoutedEventArgs e) => RestartRequested?.Invoke();

    private void SetStopButtonRunning(bool running)
    {
        StopButton.Content = running ? "结束" : "关闭";
    }

    // 只清显示，不动字幕服务的记账；无需绕回 App，事件本来就是空订阅
    private void Clear_Click(object sender, RoutedEventArgs e)
    {
        ClearLines();
        // 鼠标点完不把键盘焦点留在按钮上：避免按钮被焦点态标住，也避免随后按空格/回车误触清空。
        Keyboard.ClearFocus();
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    /// <summary>字幕行的展示形状。终稿无译文时标「未翻译」。</summary>
    public sealed record SpeechLineRow(SpeechTranscriptLine Line, CaptionStart Cut)
    {
        internal CaptionText Movie { get; init; } = Line.MovieText(Cut);
        public int SentenceId => Line.SentenceId;
        public string Source => Line.Source[Cut.Source..];
        public string Target => Line.Target[Cut.Target..];
        public bool IsFinal => Line.IsFinal;
        public bool IsUntranslated => Line.IsUntranslated && Movie.Primary.Length == 0;
        public IEnumerable<CaptionText> History => Line.HistoryText(Cut);
        public string NextSource { get; init; } = "";
        internal int? PreviewSentenceId { get; init; }
        internal int? ConnectorContextId { get; init; }
        public string MovieSourceText => StandardCaptionReading.PairedSource(Line, Cut, Movie);
        public string MovieTargetText => Movie.Primary;
        public Visibility MovieSourceVisibility =>
            string.IsNullOrWhiteSpace(MovieSourceText) ? Visibility.Collapsed : Visibility.Visible;

        // 等待译文时预留一行，让首行不会随回包上下跳。
        public Visibility MovieTargetVisibility => string.IsNullOrWhiteSpace(MovieTargetText)
            ? IsUntranslated ? Visibility.Collapsed : Visibility.Hidden
            : Visibility.Visible;

        public Visibility UntranslatedVisibility => IsUntranslated ? Visibility.Visible : Visibility.Collapsed;
    }
}
