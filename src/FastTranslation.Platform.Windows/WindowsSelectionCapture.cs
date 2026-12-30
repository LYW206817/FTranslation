using System.Runtime.InteropServices;
using System.Windows.Threading;
using FastTranslation.Core;

namespace FastTranslation.Platform.Windows;

/// <summary>
/// 钩子只记录手势，UI 线程维护选区世代。跨进程取词在后台执行，显式操作才可使用剪贴板。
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
    private CancellationTokenSource? _toolbarRead;

    public event Action<TriggerEvent>? TriggerRaised;
    public event Action<bool>? MonitorAvailabilityChanged;
    public event Action<CaptureEmptyReason>? GestureUnavailable;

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
        _monitor.AvailabilityChanged += available =>
            _dispatcher.BeginInvoke(() => MonitorAvailabilityChanged?.Invoke(available));
        _monitor.MouseButtonDown += pt => _dispatcher.BeginInvoke(() =>
        {
            DiscardPendingToolbarRequest();
            try { RawMouseDown?.Invoke(pt); } catch { }
        });
    }

    public void Start() => _monitor.Start();

    /// <summary>在 UI 线程使上一轮尚未回来的 UIA 取词失效。</summary>
    public void DiscardPendingToolbarRequest()
    {
        _toolbarGestureVersion++;
        _toolbarRead?.Cancel();
    }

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
        // 普通单击只负责收起旧浮层。尤其是点工具条本身时，不应先阻塞按钮的 Click 事件。
        var drag = _monitor.IsDrag(s);
        var (kind, order) = Classify(s, drag);
        if (order < 0) return;
        // 字幕框可以捕获鼠标，按下和抬起可能分属两个窗口。任一端在字幕窗时由它自己提交选区。
        if (_isHandledLocally(s.DownWindowHandle) || _isHandledLocally(s.SourceWindowHandle)) return;
        Diag($"gesture up={s.UpPoint.X},{s.UpPoint.Y} clicks={s.ClickCount} ibUp={s.IBeamAtUp} ibDown={s.IBeamAtDown}");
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
        // UX 方向(用户，2026-10-25)：选中文本绝不自动翻译。趁着选区还新鲜，
        // 在后台立刻捕获选区并交给工具条；显式点击「翻译」才提交这份快照。
        if (kind != TriggerKind.Hotkey && kind != TriggerKind.PillClick)
        {
            _ = RequestSelectionToolbarAsync(s, hwnd, point, processName, drag);
            return;
        }
        TriggerRaised?.Invoke(new TriggerEvent(kind, point, hwnd, processName, Environment.TickCount64));
    }

    internal static (long Window, ScreenPoint Anchor) GestureTarget(RawMouseSnapshot snapshot, bool drag) =>
        drag && snapshot.DownWindowHandle != snapshot.SourceWindowHandle
            ? (snapshot.DownWindowHandle, snapshot.DownPoint)
            : (snapshot.SourceWindowHandle, snapshot.UpPoint);

    private async Task RequestSelectionToolbarAsync(RawMouseSnapshot snapshot, long hwnd, ScreenPoint point, string sourceProcess, bool drag)
    {
        // 版本号只在 UI 线程读写；后台取词未完成时，下一次按下或字幕选区都能使它失效。
        var gestureVersion = _toolbarGestureVersion;
        var start = drag ? snapshot.DownPoint : (ScreenPoint?)null;
        var textCursor = snapshot.IBeamAtUp || (snapshot.IBeamAtDown && drag);
        using var reading = _toolbarRead = new CancellationTokenSource();
        var token = reading.Token;
        try
        {
            // Chromium 正文可以覆盖光标，也可能把 Document 藏在多层 Group 之后。
            // 先读实际选区，缺少文字或矩形时再借助光标与控件语义判断是否保留点击取词入口。
            var query = new SelectionQuery(point, hwnd, WindowPrivilege.ProcessId(hwnd), sourceProcess, start,
                RequireTextTarget: !textCursor);
            var captured = await QueryAsync(query, token);
            if (_toolbarGestureVersion != gestureVersion || !query.IsCurrent) return;
            if (captured.SourceWindowHandle == 0)
            {
                if (textCursor && captured.Failure is CaptureEmptyReason.HigherPrivilege or CaptureEmptyReason.ReadTimeout)
                    GestureUnavailable?.Invoke(captured.Failure.Value);
                return;
            }
            // 双击/三击按鼠标位置落工具条：CJK 等场景下选区可能覆盖整句，贴选区矩形会远离点击处。
            if (drag && snapshot.DownWindowHandle != snapshot.SourceWindowHandle && captured.Text.Length == 0) return;
            if (snapshot.ClickCount >= 2 && !drag) captured = captured with { AnchorAtCursor = true };
            else if (captured.Text.Length == 0 || captured.IsUnverifiedEditor) captured = captured with { DragStart = start };
            PublishSelection(gestureVersion, captured);
        }
        catch (OperationCanceledException) when (reading.IsCancellationRequested) { }
        catch (Exception ex) { _log?.Invoke($"toolbar read failed: {ex.GetType().Name}"); }
        finally { if (ReferenceEquals(_toolbarRead, reading)) _toolbarRead = null; }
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

    private Task<CapturedSelection> QueryAsync(SelectionQuery query, CancellationToken cancellationToken) =>
        UiaReadBudget.RunAsync(query.Window, () => ReadQuery(_reader, query, cancellationToken),
            query.Failed(CaptureEmptyReason.ReadTimeout), token => SelectionReaderProcess.ReadAsync(query, token),
            cancellationToken);

    internal static CapturedSelection ReadQuery(UiaSelectionReader reader, SelectionQuery query, CancellationToken cancellationToken)
    {
        if (!query.IsCurrent) return query.Failed(CaptureEmptyReason.SourceChanged);
        var access = WindowPrivilege.Inspect(query.ProcessId);
        if (ReadRestriction(access, query.CopyFocus) is { } denied) return query.Failed(denied);
        var process = ForegroundInfo.ProcessNameOf(query.Window);
        if (process.Length == 0 || !string.Equals(process, query.ProcessName, StringComparison.OrdinalIgnoreCase))
            return query.Failed(CaptureEmptyReason.SourceChanged);

        // 按下点始终决定选区来源，不能用弹条后鼠标指到的新控件替换原目标。
        var uia = query.CopyFocus ? UiaSelectionReader.ReadCopyFocus(query.Window, process)
            : reader.ReadTarget(query.DragStart ?? query.Point, process, query.Window, query.Focused,
                query.RequireTextTarget, query.PreferDocument, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (!query.IsCurrent) return query.Failed(CaptureEmptyReason.SourceChanged);
        if (uia is { IsBlocked: true }) return query.Failed(uia.Failure ?? CaptureEmptyReason.SourceChanged);
        if (uia is null) return query.Failed(CaptureEmptyReason.Unsupported);
        var captured = ToCapture(uia, query.Point, process, query.Window, query.Focused);
        // 管理员窗口允许同级读取；写回仍遵守只读约定。权限未知时不授予写回权限。
        return captured with
        {
            SourceProcessId = query.ProcessId,
            RequiresTextTarget = query.RequireTextTarget,
            IsWritable = access == WindowAccess.Normal && captured.IsWritable,
            IsUnverifiedEditor = access == WindowAccess.Normal && captured.IsUnverifiedEditor,
        };
    }

    // 管理员模式可在同级窗口读取 UIA 原文，仍不向高权限或权限未明的控件模拟按键。
    internal static CaptureEmptyReason? ReadRestriction(WindowAccess access, bool copyFocus) => access switch
    {
        WindowAccess.Higher => CaptureEmptyReason.HigherPrivilege,
        WindowAccess.Elevated or WindowAccess.Unknown when copyFocus => CaptureEmptyReason.Unsupported,
        _ => null,
    };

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
            ReadOnlyHitRuntimeId = uia.ReadOnlyHitRuntimeId,
        };
    }

    public Task<CapturedSelection> ReadSelectionAsync(ScreenPoint point, CancellationToken cancellationToken)
    {
        var hwnd = UiaEditor.RootWindow(NativeExtensions.Win32WindowFromPoint(point));
        return QueryAsync(new SelectionQuery(point, hwnd, WindowPrivilege.ProcessId(hwnd),
            ForegroundInfo.ProcessNameOf(hwnd)), cancellationToken);
    }

    public Task<CapturedSelection> ReadSelectionAsync(TriggerEvent trigger, CancellationToken cancellationToken) =>
        QueryAsync(new SelectionQuery(trigger.Point, trigger.SourceWindowHandle, WindowPrivilege.ProcessId(trigger.SourceWindowHandle),
            trigger.SourceProcessName, Focused: trigger.Kind == TriggerKind.Hotkey,
            RequireTextTarget: trigger.Kind != TriggerKind.Hotkey), cancellationToken);

    /// <summary>工具条重读仍使用划词时的窗口与落点，不能误认当前鼠标下方的其他窗口。</summary>
    public async Task<CapturedSelection> RereadAsync(CapturedSelection source, CancellationToken cancellationToken)
    {
        if (source.SourceWindowHandle == 0 || source.Failure is not null) return source;
        var query = new SelectionQuery(source.Anchor, source.SourceWindowHandle, source.SourceProcessId,
            source.SourceProcessName, source.DragStart, RequireTextTarget: source.RequiresTextTarget,
            PreferDocument: source.ReadOnlyHitRuntimeId is not null);
        var current = await QueryAsync(query, cancellationToken);
        if (current.Failure is CaptureEmptyReason.ReadTimeout && source.Text.Length > 0) return source;
        if (current.SourceWindowHandle == 0) return current;
        if (!MatchesOriginal(source, current)) return query.Failed(CaptureEmptyReason.SourceChanged);
        if (current.Text.Length == 0) return source;
        return current with { AnchorAtCursor = source.AnchorAtCursor, DragStart = source.DragStart };
    }

    internal static bool MatchesOriginal(CapturedSelection source, CapturedSelection current)
    {
        if (source.SourceWindowHandle == 0 || current.SourceWindowHandle != source.SourceWindowHandle
            || source.SourceProcessId != current.SourceProcessId
            || !string.Equals(source.SourceProcessName, current.SourceProcessName, StringComparison.OrdinalIgnoreCase)) return false;
        if (source.ReadOnlyHitRuntimeId is { } hit && (current.ReadOnlyHitRuntimeId is not { } nextHit
            || !WriteBackService.RuntimeIdEquals(hit, nextHit))) return false;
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
        var source = await QueryAsync(new SelectionQuery(anchor, sourceWindowHandle, WindowPrivilege.ProcessId(sourceWindowHandle),
            ForegroundInfo.ProcessNameOf(sourceWindowHandle)), cancellationToken);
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
        source.ReadOnlyHitRuntimeId is null && focus.Method == CaptureMethod.UiAutomation && MatchesOriginal(source, focus);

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

    private Task<CapturedSelection> CopyFocusAsync(CapturedSelection source, CancellationToken cancellationToken) =>
        QueryAsync(new SelectionQuery(source.Anchor, source.SourceWindowHandle, source.SourceProcessId,
            source.SourceProcessName, Focused: true, CopyFocus: true), cancellationToken);

    private async Task<CapturedSelection> ReadSourceCopyAsync(
        CapturedSelection source, bool keepClipboard, CancellationToken cancellationToken)
    {
        var hwnd = source.SourceWindowHandle;
        var rejected = CapturedSelection.Empty(source.Anchor) with { Failure = CaptureEmptyReason.SourceChanged };
        if (source.Failure is not null) return source;
        if (!_fallbackEnabled() || hwnd == 0 || source.ReadOnlyHitRuntimeId is not null
            || source.SourceElementRuntimeId is not { Length: > 0 } || source.SourceProcessId == 0
            || WindowPrivilege.ProcessId(hwnd) != source.SourceProcessId
            || SelectionCoordinator.IsClipboardRisky(ForegroundInfo.ProcessNameOf(hwnd))) return rejected;

        await ClipboardService.OperationGate.WaitAsync(cancellationToken);
        System.Windows.IDataObject? backup = null;
        ClipboardService.ClipboardCopy? clipboardCopy = null;
        var keepValidatedCopy = false;
        try
        {
            var beforeSeq = ClipboardService.GetSequence();
            backup = ClipboardService.SnapshotClipboard();
            if (backup is null) return rejected with { Failure = CaptureEmptyReason.ClipboardBusy };
            var before = await CopyFocusAsync(source, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (before.Failure is not null) return before;
            if (!_fallbackEnabled() || _isExcluded(before.SourceProcessName) || !CanCopyFrom(source, before)
                || WindowPrivilege.ProcessId(hwnd) != source.SourceProcessId
                || SelectionCoordinator.IsClipboardRisky(before.SourceProcessName) || beforeSeq != ClipboardService.GetSequence()
                || !ClipboardService.SendCopyToSource(hwnd)) return rejected;

            // 已经发送 Ctrl+C，取消时也要等副本出现才能安全恢复旧剪贴板。
            clipboardCopy = await Task.Run(() => ClipboardService.PollSourceCopy(1500, beforeSeq, hwnd));
            cancellationToken.ThrowIfCancellationRequested();
            if (clipboardCopy?.Text is not { Length: > 0 } text) return rejected with { Failure = CaptureEmptyReason.ClipboardNoText };
            var after = await CopyFocusAsync(source, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (after.Failure is not null) return after;
            if (!MatchesOriginal(before, after) || clipboardCopy.Sequence != ClipboardService.GetSequence()) return rejected;
            var copy = new CapturedSelection(text, [], source.Anchor, CaptureMethod.ClipboardFallback,
                before.SourceProcessName, hwnd, null, IsWritable: false) { SourceProcessId = source.SourceProcessId };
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
        DiscardPendingToolbarRequest();
        _monitor.Dispose();
    }
}
