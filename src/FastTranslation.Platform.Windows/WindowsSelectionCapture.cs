using System.Runtime.InteropServices;
using System.Windows.Threading;
using FastTranslation.Core;

namespace FastTranslation.Platform.Windows;

/// <summary>
/// 把 LL 钩子事件流接到协调器上：门控决策都跑在 UI 线程
/// (M0 D2)，先试 UIA，失败再回退到剪贴板。实现 Core 的取词接口。
/// </summary>
public sealed class WindowsSelectionCapture : ISelectionCapture, IDisposable
{
    private readonly LowLevelMouseMonitor _monitor;
    private readonly UiaSelectionReader _reader;

    private readonly Func<bool> _fallbackEnabled;
    private readonly Func<string, bool> _isExcluded;
    private readonly Func<long, bool> _isHandledLocally;
    private readonly Dispatcher _dispatcher;
    private readonly Action<string>? _log;
    private long _toolbarGestureVersion;

    public event Action<TriggerEvent>? TriggerRaised;

    /// <summary>每次鼠标左键按下(物理像素)都会触发——用于点击外部关闭。</summary>
    public event Action<ScreenPoint>? RawMouseDown;

    /// <summary>
    /// 选区鼠标抬起时触发，并立刻携带当场捕获的选区(越新成功率越高，
    /// 见 M0)。没有可读文本时选区为空——界面仍会显示工具条。
    /// </summary>
    public event Action<CapturedSelection>? SelectionToolbarRequested;

    public WindowsSelectionCapture(
        Dispatcher dispatcher,
        Func<bool>? fallbackEnabled = null,
        Action<string>? log = null,
        Func<string, bool>? isExcluded = null,
        Func<long, bool>? isHandledLocally = null)
    {
        _dispatcher = dispatcher;
        _fallbackEnabled = fallbackEnabled ?? (() => true);
        _isExcluded = isExcluded ?? (_ => false);
        _isHandledLocally = isHandledLocally ?? (_ => false);
        _log = log;
        _monitor = new LowLevelMouseMonitor();
        _reader = new UiaSelectionReader();
        _monitor.MouseGesture += OnGesture;
        _monitor.MouseButtonDown += pt => _dispatcher.BeginInvoke(() =>
        {
            DiscardPendingToolbarRequest();
            try { RawMouseDown?.Invoke(pt); } catch { }
        });
    }

    public void Start() => _monitor.Start();

    /// <summary>在 UI 线程使上一轮尚未回来的 UIA 取词失效。</summary>
    public void DiscardPendingToolbarRequest() => _toolbarGestureVersion++;

    private void OnGesture(RawMouseSnapshot snapshot)
    {
        // 钩子线程 → 派发；下面的决策需要 UIA + 光标，不能耗在钩子预算里
        _dispatcher.BeginInvoke(() =>
        {
            try { HandleGesture(snapshot); }
            catch (Exception ex) { _log?.Invoke($"gate error: {ex.Message}"); }
        });
    }

    private void HandleGesture(RawMouseSnapshot s)
    {
        // 字幕框可以捕获鼠标，按下和抬起可能分属两个窗口。任一端在字幕窗时由它自己提交选区。
        if (_isHandledLocally(s.DownWindowHandle) || _isHandledLocally(s.SourceWindowHandle)) return;
        Diag($"gesture up={s.UpPoint.X},{s.UpPoint.Y} clicks={s.ClickCount} ibUp={s.IBeamAtUp} ibDown={s.IBeamAtDown}");
        var drag = _monitor.IsDrag(s);
        // M0 D2 门控：便宜的「光标形状」检查 OR(按下时是 I-beam + 发生了拖动)OR 语义化 UIA 检查。
        var cursorPass = s.IBeamAtUp || (s.IBeamAtDown && drag);
        var (kind, order) = Classify(s, drag);
        // 源应用可能捕获鼠标，拖出窗口后松手，下面的窗口并未参与选择。
        var (hwnd, point) = GestureTarget(s, drag);
        if (hwnd == 0) return;
        var processName = ForegroundInfo.ProcessNameOf(hwnd);
        // 被排除的应用连工具条都不该出现——在这里拒绝还能跳过
        // 昂贵的 UIA 门控，协调器自己的检查仍作为第二道防线
        if (_isExcluded(processName))
        {
            Diag($"gate reject kind={kind} proc={processName} reason=excluded");
            return;
        }
        if (!cursorPass && !UiaSelectionReader.LooksTextual(drag ? s.DownPoint : point))
        {
            Diag($"gate reject kind={kind} proc={processName} hwnd=0x{hwnd:X}");
            return;
        }
        Diag($"gate pass kind={kind} proc={processName} hwnd=0x{hwnd:X}");
        // UX 方向(用户，2026-10-25)：选中文本绝不自动翻译。趁着选区还新鲜，
        // 在后台立刻捕获选区并交给工具条；显式点击「翻译」才提交这份快照。
        if (kind != TriggerKind.Hotkey && kind != TriggerKind.PillClick)
        {
            RequestSelectionToolbar(s, hwnd, point, processName, drag);
            return;
        }
        if (order >= 0)
            TriggerRaised?.Invoke(new TriggerEvent(kind, point, hwnd, processName, Environment.TickCount64));
    }

    internal static (long Window, ScreenPoint Anchor) GestureTarget(RawMouseSnapshot snapshot, bool drag) =>
        drag && snapshot.DownWindowHandle != snapshot.SourceWindowHandle
            ? (snapshot.DownWindowHandle, snapshot.DownPoint)
            : (snapshot.SourceWindowHandle, snapshot.UpPoint);

    private void RequestSelectionToolbar(RawMouseSnapshot snapshot, long hwnd, ScreenPoint point, string sourceProcess, bool drag)
    {
        // 版本号只在 UI 线程读写；后台取词未完成时，下一次按下或字幕选区都能使它失效。
        var gestureVersion = _toolbarGestureVersion;
        _ = Task.Run(() =>
        {
            CapturedSelection captured;
            var start = drag ? snapshot.DownPoint : (ScreenPoint?)null;
            try { captured = ReadSelectionAt(point, sourceProcess, hwnd, start); }
            catch
            {
                // 保留原窗口供工具条反馈。没有原控件标识时不能向当前焦点发送 Ctrl+C。
                captured = CapturedSelection.Failed(point, sourceProcess, hwnd);
            }
            // 双击/三击按鼠标位置落工具条：CJK 等场景下选区可能覆盖整句，贴选区矩形会远离点击处。
            if (drag && snapshot.DownWindowHandle != snapshot.SourceWindowHandle && captured.Text.Length == 0) return;
            if (snapshot.ClickCount >= 2 && !drag) captured = captured with { AnchorAtCursor = true };
            else if (captured.Text.Length == 0 || captured.IsUnverifiedEditor) captured = captured with { DragStart = start };
            _dispatcher.BeginInvoke(() => PublishSelection(gestureVersion, captured));
        });
    }

    private void PublishSelection(long gestureVersion, CapturedSelection captured)
    {
        if (_toolbarGestureVersion != gestureVersion || captured.SourceWindowHandle == 0) return;
        try
        {
            Diag("toolbar requested, captured=" + captured.Text.Length + "ch writable=" + captured.IsWritable);
            SelectionToolbarRequested?.Invoke(captured);
        }
        catch (Exception ex) { _log?.Invoke($"toolbar event error: {ex.Message}"); }
    }

    private static (TriggerKind kind, int order) Classify(RawMouseSnapshot s, bool drag) => s.ClickCount switch
    {
        2 => (TriggerKind.DoubleClick, 0),
        >= 3 => (TriggerKind.TripleClick, 0),
        _ when drag => (TriggerKind.DragSelect, 0),
        _ => (TriggerKind.Hotkey, -1), // 不带拖动的普通单击：不取词
    };

    private static readonly bool DebugTrace = Environment.GetEnvironmentVariable("FT_DEBUG") == "1";

    /// <summary>供本类之外的昂贵日志字符串插值使用。</summary>
    public static bool DebugEnabled => DebugTrace;

    /// <summary>无锚点捕获(兜底失败等)时的当前光标位置。</summary>
    public static ScreenPoint CurrentCursorPoint()
    {
        try
        {
            var ci = new NativeMethods.CURSORINFO { cbSize = Marshal.SizeOf<NativeMethods.CURSORINFO>() };
            if (NativeMethods.GetCursorInfo(ref ci)) return new ScreenPoint(ci.ptScreenPos.X, ci.ptScreenPos.Y);
        }
        catch { }
        return default;
    }

    /// <summary>把源窗口(归一到它的 GA_ROOT)带到前台——
    /// 用户选完文本又切换了窗口时，剪贴板兜底会用到。</summary>
    /// <returns>真正切换了前台时返回 true；调用方只需在这种情况下等待焦点落稳。</returns>
    public static bool SwitchSourceToForeground(long windowHandle)
    {
        try
        {
            if (windowHandle == 0) return false;
            var root = NativeMethods.GetAncestor((IntPtr)windowHandle, 2 /* GA_ROOT：顶层根窗口 */);
            var target = root != IntPtr.Zero ? root : (IntPtr)windowHandle;
            if (NativeMethods.GetForegroundWindow() == target) return false;
            NativeMethods.SwitchToThisWindow(target, false);
            return true;
        }
        catch { return false; }
    }

    public static void Diag(string message)
    {
        if (!DebugTrace) return;
        try { System.IO.File.AppendAllText(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "ft-debug.log"), $"[{DateTime.Now:HH:mm:ss.fff}] {message}" + Environment.NewLine); } catch { }
    }

    internal static IReadOnlyList<ScreenRect> ToScreenRects(IEnumerable<System.Windows.Rect> rectangles) =>
        rectangles
            .Where(r => !r.IsEmpty && r.Width > 0 && r.Height > 0)
            .Select(r => new ScreenRect((int)r.X, (int)r.Y, (int)r.Width, (int)r.Height))
            .ToList();

    private CapturedSelection ReadSelectionAt(ScreenPoint point, string? process, long hwnd,
        ScreenPoint? dragStart = null, bool focused = false)
    {
        // 拖到框外松手时，起点仍在原编辑区。保留抬手位置用于工具条和 PDF 版面计算。
        var uia = _reader.ReadTarget(dragStart ?? point, process, hwnd, focused);
        // 起点无法定位时不能改读松手位置的另一个控件，后续兜底会复核焦点。
        return ToCapture(uia, point, process, hwnd, focused);
    }

    private static CapturedSelection ToCapture(UiaSelection? uia, ScreenPoint point, string? process, long hwnd, bool focused)
    {
        if (uia is { IsBlocked: true }) return CapturedSelection.Empty(point);
        if (uia is null) return CapturedSelection.Failed(point, process ?? string.Empty, hwnd);
        var anchor = point;
        var rects = ToScreenRects(uia.Rects);
        if (focused && rects.Count > 0) anchor = new ScreenPoint(rects[0].X, rects[0].Y);
        return new CapturedSelection(uia.Text, rects, anchor, CaptureMethod.UiAutomation,
            process ?? ForegroundInfo.ProcessNameOf(uia.SourceWindowHandle),
            uia.SourceWindowHandle, uia.RuntimeId, uia.IsWritable)
        {
            IsUnverifiedEditor = uia.IsUnverifiedEditor,
        };
    }

    public Task<CapturedSelection> ReadSelectionAsync(ScreenPoint point, CancellationToken cancellationToken) =>
        Task.Run(() => ReadSelectionAt(point, null, 0), cancellationToken);

    public Task<CapturedSelection> ReadSelectionAsync(TriggerEvent trigger, CancellationToken cancellationToken) =>
        Task.Run(() => ReadSelectionAt(trigger.Point, trigger.SourceProcessName, trigger.SourceWindowHandle,
            focused: trigger.Kind == TriggerKind.Hotkey), cancellationToken);

    /// <summary>工具条重读仍使用划词时的窗口与落点，不能误认当前鼠标下方的其他窗口。</summary>
    public Task<CapturedSelection> RereadAsync(CapturedSelection source, CancellationToken cancellationToken) =>
        Task.Run(() =>
        {
            if (source.SourceWindowHandle == 0) return source;
            var current = ReadSelectionAt(source.Anchor, source.SourceProcessName, source.SourceWindowHandle, source.DragStart);
            if (current.SourceWindowHandle == 0) return current;
            if (!MatchesOriginal(source, current)) return source;
            if (current.Text.Length == 0) return source;
            return current with { AnchorAtCursor = source.AnchorAtCursor, DragStart = source.DragStart };
        }, cancellationToken);

    internal static bool MatchesOriginal(CapturedSelection source, CapturedSelection current)
    {
        if (source.SourceWindowHandle == 0 || current.SourceWindowHandle != source.SourceWindowHandle) return false;
        if (source.SourceElementRuntimeId is not { Length: > 0 } expected
            || current.SourceElementRuntimeId is not { } actual || !WriteBackService.RuntimeIdEquals(expected, actual))
            return false;
        if (source.Text.Length > 0 && !WriteBackService.SameText(source.Text, current.Text)) return false;
        return WriteBackService.SameSelectionBounds(source.Rects, current.Rects);
    }

    public Task<CapturedSelection> ReadViaClipboardAsync(CapturedSelection source, CancellationToken cancellationToken) =>
        ReadViaClipboardAsync(source, keepClipboard: false, cancellationToken);

    public Task<CapturedSelection> ReadViaClipboardAsync(
        long sourceWindowHandle, ScreenPoint anchor, CancellationToken cancellationToken)
        => ReadViaClipboardAsync(sourceWindowHandle, anchor, cancellationToken, keepClipboard: false);

    /// <summary>
    /// <paramref name="keepClipboard"/> 为 true 时（用户点「复制」），成功拿到的新剪贴板内容就是
    /// 选区原文，保留它可省掉一次恢复和再写入，也避免第二次写剪贴板时的占用/延迟。
    /// </summary>
    public async Task<CapturedSelection> ReadViaClipboardAsync(
        long sourceWindowHandle, ScreenPoint anchor, CancellationToken cancellationToken, bool keepClipboard)
    {
        if (sourceWindowHandle == 0) return CapturedSelection.Empty(anchor);
        var source = await Task.Run(() => ReadSelectionAt(anchor, null, sourceWindowHandle), cancellationToken);
        return await ReadViaClipboardAsync(source, keepClipboard, cancellationToken);
    }

    /// <summary>用这次工具条快照中的窗口和拖选端点取词。复制保留原文，取词失败返回空文本。</summary>
    public async Task<CapturedSelection> ReadViaClipboardAsync(
        CapturedSelection source, bool keepClipboard, CancellationToken cancellationToken)
    {
        var captured = await ReadSourceCopyAsync(source, keepClipboard, cancellationToken);
        // 复制保留阅读器原文；仅翻译在释放剪贴板锁后整理 PDF 版面。
        if (keepClipboard || captured.Text.Length == 0 || source.IsUnverifiedEditor) return captured;
        return await BrowserPdfLayout.PrepareTranslationAsync(captured, source.DragStart, cancellationToken);
    }

    internal static bool CanCopyFrom(CapturedSelection source, CapturedSelection focus) =>
        focus.Method == CaptureMethod.UiAutomation && MatchesOriginal(source, focus);

    internal static CapturedSelection ResolveEditorCopy(CapturedSelection source, CapturedSelection copy,
        CapturedSelection focused)
    {
        // 已发现来源矛盾时连原文也要拒绝。否则另一个输入框里的文字会被送去翻译。
        if (copy.Method != CaptureMethod.ClipboardFallback || copy.SourceWindowHandle != source.SourceWindowHandle
            || !CanCopyFrom(source, focused)
            || focused.Text.Length > 0 && !WriteBackService.SameText(copy.Text, focused.Text))
            return CapturedSelection.Empty(source.Anchor);

        if (source.IsUnverifiedEditor && focused.CanWriteBack)
            return focused with { Anchor = source.Anchor, AnchorAtCursor = source.AnchorAtCursor };
        return copy with { IsUnverifiedEditor = source.IsUnverifiedEditor && focused.IsUnverifiedEditor };
    }

    private static Task<CapturedSelection> CopyFocusAsync(CapturedSelection source, CancellationToken cancellationToken) =>
        Task.Run(() =>
        {
            var hwnd = source.SourceWindowHandle;
            var process = ForegroundInfo.ProcessNameOf(hwnd);
            var focus = UiaSelectionReader.ReadCopyFocus(hwnd, process);
            return focus is null ? CapturedSelection.Empty(source.Anchor)
                : ToCapture(focus, source.Anchor, process, hwnd, focused: true);
        }, cancellationToken);

    private async Task<CapturedSelection> ReadSourceCopyAsync(
        CapturedSelection source, bool keepClipboard, CancellationToken cancellationToken)
    {
        var hwnd = source.SourceWindowHandle;
        var rejected = CapturedSelection.Empty(source.Anchor);
        if (!_fallbackEnabled() || hwnd == 0 || source.SourceElementRuntimeId is not { Length: > 0 }
            || SelectionCoordinator.IsClipboardRisky(ForegroundInfo.ProcessNameOf(hwnd)))
            return rejected;

        await ClipboardService.OperationGate.WaitAsync(cancellationToken);
        System.Windows.IDataObject? backup = null;
        ClipboardService.ClipboardCopy? clipboardCopy = null;
        var keepValidatedCopy = false;
        try
        {
            var beforeSeq = ClipboardService.GetSequence();
            backup = ClipboardService.SnapshotClipboard();
            if (backup is null) return rejected;
            var before = await CopyFocusAsync(source, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (!_fallbackEnabled() || _isExcluded(before.SourceProcessName) || !CanCopyFrom(source, before)
                || SelectionCoordinator.IsClipboardRisky(before.SourceProcessName) || beforeSeq != ClipboardService.GetSequence()
                || !ClipboardService.SendCopyToSource(hwnd)) return rejected;

            // 已经发送 Ctrl+C，取消时也要等副本出现才能安全恢复旧剪贴板。
            clipboardCopy = await Task.Run(() => ClipboardService.PollSourceCopy(1500, beforeSeq, hwnd));
            cancellationToken.ThrowIfCancellationRequested();
            if (clipboardCopy?.Text is not { Length: > 0 } text) return rejected;
            var after = await CopyFocusAsync(source, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (!MatchesOriginal(before, after) || clipboardCopy.Sequence != ClipboardService.GetSequence()) return rejected;
            var copy = new CapturedSelection(text, [], source.Anchor, CaptureMethod.ClipboardFallback,
                before.SourceProcessName, hwnd, null, IsWritable: false);
            var resolved = ResolveEditorCopy(source, copy, after);
            keepValidatedCopy = keepClipboard && resolved.Text.Length > 0;
            return keepValidatedCopy ? copy : resolved;
        }
        finally
        {
            try
            {
                if (!keepValidatedCopy) clipboardCopy?.RestoreIfCurrent(backup, hwnd);
            }
            finally { ClipboardService.OperationGate.Release(); }
        }
    }

    /// <summary>与写回服务共用同一个选区读取器。</summary>
    public UiaSelectionReader Reader => _reader;

    public void Dispose()
    {
        _monitor.Dispose();
    }
}
