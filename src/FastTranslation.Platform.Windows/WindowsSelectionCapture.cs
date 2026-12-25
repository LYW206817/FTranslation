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
        var processName = ForegroundInfo.ProcessNameOf(s.SourceWindowHandle);
        // 被排除的应用连工具条都不该出现——在这里拒绝还能跳过
        // 昂贵的 UIA 门控，协调器自己的检查仍作为第二道防线
        if (_isExcluded(processName))
        {
            Diag($"gate reject kind={kind} proc={processName} reason=excluded");
            return;
        }
        if (!cursorPass && !UiaSelectionReader.LooksTextual(s.UpPoint))
        {
            Diag($"gate reject kind={kind} proc={processName} hwnd=0x{s.SourceWindowHandle:X}");
            return;
        }
        Diag($"gate pass kind={kind} proc={processName} hwnd=0x{s.SourceWindowHandle:X}");
        // UX 方向(用户，2026-10-25)：选中文本绝不自动翻译。趁着选区还新鲜，
        // 在后台立刻捕获选区并交给工具条；显式点击「翻译」才提交这份快照。
        if (kind != TriggerKind.Hotkey && kind != TriggerKind.PillClick)
        {
            RequestSelectionToolbar(s);
            return;
        }
        if (order >= 0)
            TriggerRaised?.Invoke(new TriggerEvent(kind, s.UpPoint, s.SourceWindowHandle, processName, Environment.TickCount64));
    }

    private void RequestSelectionToolbar(RawMouseSnapshot snapshot)
    {
        // 版本号只在 UI 线程读写；后台取词未完成时，下一次按下或字幕选区都能使它失效。
        var gestureVersion = _toolbarGestureVersion;
        var point = snapshot.UpPoint;
        var hwnd = snapshot.SourceWindowHandle;
        var sourceProcess = ForegroundInfo.ProcessNameOf(hwnd);
        _ = Task.Run(() =>
        {
            CapturedSelection captured;
            try { captured = ReadSelectionAt(point, sourceProcess, hwnd); }
            catch
            {
                // UIA 异常与空选区一样要保留原窗口，点击工具条时仍可走剪贴板兜底。
                captured = CapturedSelection.Failed(point, sourceProcess, hwnd);
            }
            // 双击/三击按鼠标位置落工具条：CJK 等场景下选区可能覆盖整句，贴选区矩形会远离点击处。
            if (snapshot.ClickCount >= 2) captured = captured with { AnchorAtCursor = true };
            _dispatcher.BeginInvoke(() => PublishSelection(gestureVersion, captured));
        });
    }

    private void PublishSelection(long gestureVersion, CapturedSelection captured)
    {
        if (_toolbarGestureVersion != gestureVersion) return;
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

    private static IReadOnlyList<ScreenRect> ToScreenRects(UiaSelection selection) =>
        selection.Rects
            .Where(r => !r.IsEmpty && r.Width > 0 && r.Height > 0)
            .Select(r => new ScreenRect((int)r.X, (int)r.Y, (int)r.Width, (int)r.Height))
            .ToList();

    private CapturedSelection ReadSelectionAt(ScreenPoint point, string? sourceProcessName = null, long fallbackWindowHandle = 0)
    {
        var uia = _reader.ReadAt(point, sourceProcessName);
        // 失败时保留源窗口：Chromium 的 TextPattern 返回空文本的页面
        // (Qwen AI 等)仍然要能走到点击时的 Ctrl+C 兜底(v21)
        if (uia is null || string.IsNullOrEmpty(uia.Text))
            return CapturedSelection.Failed(point, sourceProcessName ?? string.Empty, fallbackWindowHandle);
        var rects = ToScreenRects(uia);
        // 无窗口元素(Chromium)没有 hwnd——由触发源的 GA_ROOT 补上
        var sourceWindow = uia.SourceWindowHandle != 0 ? uia.SourceWindowHandle : fallbackWindowHandle;
        return new CapturedSelection(
            uia.Text, rects, point, CaptureMethod.UiAutomation,
            !string.IsNullOrEmpty(sourceProcessName) ? sourceProcessName : ForegroundInfo.ProcessNameOf(sourceWindow),
            sourceWindow, uia.RuntimeId, uia.IsWritable && uia.RuntimeId is { Length: > 0 });
    }

    public Task<CapturedSelection> ReadSelectionAsync(ScreenPoint point, CancellationToken cancellationToken)
    {
        var uia = _reader.ReadAt(point);
        if (uia is null || string.IsNullOrEmpty(uia.Text))
        {
            return Task.FromResult(CapturedSelection.Empty(point));
        }
        return Task.FromResult(new CapturedSelection(
            uia.Text, ToScreenRects(uia), point, CaptureMethod.UiAutomation,
            ForegroundInfo.ProcessNameOf(uia.SourceWindowHandle), uia.SourceWindowHandle,
            uia.RuntimeId, uia.IsWritable && uia.RuntimeId is { Length: > 0 }));
    }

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
        if (!_fallbackEnabled())
            return CapturedSelection.Failed(anchor, ForegroundInfo.ProcessNameOf(sourceWindowHandle), sourceWindowHandle);
        // 调用方(UI 线程)：先完整快照剪贴板(所有格式——只备份文本
        // 会毁掉图片/文件内容，bugbot P1)，然后同步发出 Ctrl+C
        await ClipboardService.OperationGate.WaitAsync(cancellationToken);
        System.Windows.IDataObject? backup = null;
        ClipboardService.ClipboardCopy? clipboardCopy = null;
        try
        {
            var beforeSeq = ClipboardService.GetSequence();
            backup = ClipboardService.SnapshotClipboard();
            // 排队时用户可能切换了前台。继续使用触发时记录的窗口，避免误复制到别处。
            if (beforeSeq != ClipboardService.GetSequence() || !ClipboardService.SendCopyToSource(sourceWindowHandle))
            {
                return CapturedSelection.Failed(anchor, ForegroundInfo.ProcessNameOf(sourceWindowHandle), sourceWindowHandle);
            }
            // 用 Win32 在工作线程上轮询(不需要 STA)——以前的 Thread.Sleep 循环
            // 跑在 UI 线程上，每次点击都把它冻住最多 1.5 秒(bugbot P1)
            clipboardCopy = await Task.Run(() => ClipboardService.PollSourceCopy(1500, beforeSeq, sourceWindowHandle));
            cancellationToken.ThrowIfCancellationRequested();
            return clipboardCopy?.Text is not { Length: > 0 } text
                ? CapturedSelection.Failed(anchor, ForegroundInfo.ProcessNameOf(sourceWindowHandle), sourceWindowHandle)
                : new CapturedSelection(
                    // Ctrl+C 只能证明复制成功，没有可复核的元素和选区供写回使用。
                    text, Array.Empty<ScreenRect>(), anchor, CaptureMethod.ClipboardFallback,
                    ForegroundInfo.ProcessNameOf(sourceWindowHandle), sourceWindowHandle, null, IsWritable: false);
        }
        finally
        {
            // 复制之后用户可能已经重新复制。只恢复本次观测到的来源剪贴板，且恢复前再次核验。
            // 点「复制」且已拿到文本时保留选中的原文，不再恢复旧剪贴板。
            try
            {
                if (!(keepClipboard && clipboardCopy?.Text is { Length: > 0 }))
                    clipboardCopy?.RestoreIfCurrent(backup, sourceWindowHandle);
            }
            finally { ClipboardService.OperationGate.Release(); }
        }
    }

    /// <summary>静态辅助方法，让剪贴板兜底能复用这个读取器(写回校验)。</summary>
    public UiaSelectionReader Reader => _reader;

    public void Dispose()
    {
        _monitor.Dispose();
    }
}
