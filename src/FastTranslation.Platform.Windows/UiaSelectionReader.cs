using System.Windows.Automation;
using System.Windows.Automation.Text;
using FastTranslation.Core;

namespace FastTranslation.Platform.Windows;

public sealed record UiaSelection(
    string Text,
    IReadOnlyList<System.Windows.Rect> Rects,
    long SourceWindowHandle,
    int[]? RuntimeId,
    bool IsWritable)
{
    internal bool IsUnverifiedEditor { get; init; }
    internal bool IsBlocked { get; init; }
    internal bool HasReadOnlyRange { get; init; }
}

/// <summary>
/// T10：UIA 选区读取器。M0 的经验都固化在这里：
/// - 一次遍历同时快照文本和矩形(Chromium 会重建自己的树，再次读取会返回 Empty)
/// - 一般查找 6 层，发现可写文字节点后继续找真正接收键盘输入的宿主
/// - 默认重试预算 400ms，未读到文字时仅允许对可核验的原控件使用剪贴板兜底
/// </summary>
public sealed class UiaSelectionReader
{
    private readonly int _timeoutMs;
    private readonly int _warmupRetries;

    public UiaSelectionReader(int timeoutMs = 400, int warmupRetries = 3)
    {
        _timeoutMs = timeoutMs;
        _warmupRetries = warmupRetries;
    }

    public UiaSelection? ReadAt(ScreenPoint point, string? sourceProcessName = null) =>
        ReadTarget(point, sourceProcessName, 0, focused: false) is { Text.Length: > 0 } selection ? selection : null;

    internal UiaSelection? ReadTarget(ScreenPoint point, string? process, long sourceWindow, bool focused)
    {
        var deadline = Environment.TickCount64 + _timeoutMs;
        UiaSelection? editor = null;
        UiaSelection? origin = null;
        for (var attempt = 0; attempt <= _warmupRetries; attempt++)
        {
            try
            {
                if (focused && NativeMethods.GetForegroundWindow() != (nint)sourceWindow) return null;
                var hit = focused ? AutomationElement.FocusedElement
                    : AutomationElement.FromPoint(new System.Windows.Point(point.X, point.Y));
                // 内置 PDF 能把高亮错报到另一行，不能从它的父级恢复写回。
                if (hit is null || UiaEditor.IsProtected(hit)) return Blocked;
                var hwnd = focused ? UiaEditor.RootWindow(hit)
                    : UiaEditor.RootWindow(NativeExtensions.Win32WindowFromPoint(point));
                if (sourceWindow != 0 && hwnd != sourceWindow) return Blocked;
                var pdf = FindBrowserPdfBody(hit);
                var anchor = ReadOnlyAnchor(pdf ?? hit, hwnd);
                if (origin is not null && !SameElement(origin, anchor)) return Blocked;
                origin ??= anchor;
                if (pdf is not null) return anchor;
                var selection = ReadElement(hit, process ?? ForegroundInfo.ProcessNameOf(hwnd), hwnd);
                // 50ms 的 UIA 预热间隔也可能换框。先锁定首次命中和编辑宿主，不能采用后来出现的新控件。
                if (editor is not null && selection is not null && !SameElement(editor, selection)) return Blocked;
                if (selection is { Text.Length: > 0 } or { IsBlocked: true }) return selection;
                editor ??= selection;
            }
            catch (Exception ex) when (UiaEditor.IsProviderError(ex)) { /* UIA 正在重建，预算内重试 */ }
            if (attempt == _warmupRetries || Environment.TickCount64 >= deadline) break;
            Thread.Sleep(50);
        }
        return editor ?? (focused ? null : FocusedEditorAt(point, sourceWindow, process)) ?? origin;
    }

    private static readonly UiaSelection Blocked = new("", [], 0, null, false) { IsBlocked = true };

    private static UiaSelection ReadOnlyAnchor(AutomationElement element, long hwnd) =>
        new("", [], hwnd, TryRuntimeId(element), false);

    private static int[]? TryRuntimeId(AutomationElement element)
    {
        try { return element.GetRuntimeId(); }
        catch (Exception ex) when (UiaEditor.IsProviderError(ex)) { return null; }
    }

    internal static bool SameElement(UiaSelection original, UiaSelection current) =>
        original.SourceWindowHandle != 0 && current.SourceWindowHandle == original.SourceWindowHandle
        && original.RuntimeId is { Length: > 0 } first && current.RuntimeId is { } next
        && WriteBackService.RuntimeIdEquals(first, next);

    // 在剪贴板锁内使用。无法确认焦点归属或密码状态时不允许模拟复制。
    internal static UiaSelection? ReadCopyFocus(long hwnd, string process)
    {
        try
        {
            if (hwnd == 0 || NativeMethods.GetForegroundWindow() != (nint)hwnd) return null;
            var focus = AutomationElement.FocusedElement;
            if (focus is null || UiaEditor.RootWindow(focus) != hwnd || UiaEditor.IsProtected(focus)) return null;
            // PDF 只能用阅读器自己的副本，保留焦点标识以防复制期间切换标签页。
            if (FindBrowserPdfBody(focus) is { } pdf) return ReadOnlyAnchor(pdf, hwnd);
            return ReadElement(focus, process, hwnd) ?? ReadOnlyAnchor(focus, hwnd);
        }
        catch (Exception ex) when (UiaEditor.IsProviderError(ex)) { return null; }
    }

    private static UiaSelection? FocusedEditorAt(ScreenPoint point, long hwnd, string? process)
    {
        // 自绘控件可能把鼠标命中报告给外壳。仅在同一窗口、焦点编辑区覆盖划词起点时补读。
        if (hwnd == 0 || NativeMethods.GetForegroundWindow() != (nint)hwnd) return null;
        try
        {
            var focus = AutomationElement.FocusedElement;
            if (focus is null || !focus.Current.BoundingRectangle.Contains(point.X, point.Y)
                || UiaEditor.RootWindow(focus) != hwnd) return null;
            if (UiaEditor.IsProtected(focus)) return Blocked;
            if (FindBrowserPdfBody(focus) is not null) return null;
            var found = ReadElement(focus, process ?? ForegroundInfo.ProcessNameOf(hwnd), hwnd);
            if (found is { IsBlocked: true }) return found;
            if (found is not ({ IsWritable: true } or { IsUnverifiedEditor: true })) return null;
            return NativeMethods.GetForegroundWindow() == (nint)hwnd ? found : null;
        }
        catch (Exception ex) when (UiaEditor.IsProviderError(ex)) { return null; }
    }

    internal static UiaSelection? ReadElement(AutomationElement hit, string process, long hwnd)
    {
        UiaSelection? leaf = null;
        var element = hit;
        var depth = 6;
        for (var level = 0; level < depth && element is not null; level++)
        {
            if (element.Current.IsPassword) return Blocked;
            // Word 的段落也是 Edit，却不能接收焦点。保留它读到的文字，沿父级找真正的文档。
            var candidate = UiaEditor.CanReceiveInput(element);
            if (element.TryGetCurrentPattern(TextPattern.Pattern, out var value) && value is TextPattern pattern)
            {
                var selection = Snapshot(pattern, element, process, hwnd);
                if (candidate && selection is not null)
                {
                    return MergeSelection(leaf, selection, leaf is not null && BrowserEditRange.IsFocusedEdit(element));
                }
                if (selection is { Text.Length: > 0 }) leaf ??= selection;
                if (leaf is { IsUnverifiedEditor: true }) depth = UiaEditor.MaxParentDepth;
            }
            else if (candidate && (element.Current.ControlType == ControlType.Edit || element.Current.ControlType == ControlType.Document))
            {
                var field = AttachSource(element, process, hwnd, "", [], null, false);
                if (field is not null) return MergeSelection(leaf, field);
            }
            element = TreeWalker.ControlViewWalker.GetParent(element);
        }
        return leaf;
    }

    // 只有 ValuePattern 的编辑宿主也要保留内层已读到的文字和位置，不能凭此恢复写回。
    internal static UiaSelection MergeSelection(UiaSelection? leaf, UiaSelection host, bool focusedBrowserEdit = false)
    {
        if (leaf is { HasReadOnlyRange: true }) return leaf;
        if (leaf is null || host.IsWritable && host.Text == leaf.Text) return host;
        // Chromium 的内层 Text 只能返回当前节点的一段。必须同时命中宿主选区的文字和位置。
        if (focusedBrowserEdit && host.IsWritable && leaf.IsUnverifiedEditor && leaf.Text.Length > 0
            && host.SourceWindowHandle == leaf.SourceWindowHandle && host.Text.Contains(leaf.Text, StringComparison.Ordinal)
            && leaf.Rects.Count > 0 && leaf.Rects.All(part => host.Rects.Any(rect => rect.IntersectsWith(part))))
            return host;
        if (host.IsUnverifiedEditor) return host with { Text = leaf.Text, Rects = leaf.Rects };
        return host.IsWritable ? leaf : leaf with { IsUnverifiedEditor = false };
    }

    internal static AutomationElement? FindBrowserPdfBody(AutomationElement? element)
    {
        if (element is null || element.Current.FrameworkId != "Chrome") return null;

        var walker = TreeWalker.ControlViewWalker;
        for (var level = 0; level < 6 && element is not null; level++, element = walker.GetParent(element))
        {
            if (element.Current.ControlType != ControlType.Document) continue;
            // 同一位置可能命中正文里的文字，也可能只命中外层 RootWebArea。
            // 只认相邻的两层文档，不能因为网页的标题或文件名含 PDF 就改走复制。
            var hitWebArea = element.Current.AutomationId == "RootWebArea";
            var body = hitWebArea ? walker.GetFirstChild(element) : element;
            if (body is null || body.Current.ControlType != ControlType.Document) return null;
            var host = hitWebArea ? element : walker.GetParent(element);
            if (host is null || host.Current.AutomationId != "RootWebArea") return null;
            var doc = body.Current;
            return IsBrowserPdfDocument(doc.FrameworkId, doc.AutomationId, doc.Name, host.Current.Name) ? body : null;
        }
        return null;
    }

    internal static bool IsBrowserPdfDocument(string framework, string automationId, string name, string? parentWebArea)
        => framework == "Chrome" && string.IsNullOrEmpty(automationId)
            && (name.Contains("PDF", StringComparison.OrdinalIgnoreCase)
                || string.Equals(parentWebArea, "PDF Document", StringComparison.OrdinalIgnoreCase));

    /// <summary>仅检查指定窗口的当前焦点控件，不遍历同窗的其他输入框。</summary>
    public bool TextContainsInWindow(long windowHandle, string substring)
    {
        try
        {
            var focus = AutomationElement.FocusedElement;
            return windowHandle != 0 && focus is not null && UiaEditor.RootWindow(focus) == windowHandle
                && !UiaEditor.IsProtected(focus) && ContainsWrittenText(focus, substring);
        }
        catch (Exception ex) when (UiaEditor.IsProviderError(ex)) { return false; }
    }

    // 从当前光标向前核对。若编辑器拒绝粘贴，不能把同一文档别处已有的译文误当作成功。
    internal bool ContainsWrittenText(AutomationElement target, string text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        try
        {
            if (!target.TryGetCurrentPattern(TextPattern.Pattern, out var tp) || tp is not TextPattern pattern
                || pattern.GetSelection() is not [var selection]) return false;
            var aroundCaret = selection.Clone();
            aroundCaret.MoveEndpointByRange(TextPatternRangeEndpoint.Start, selection, TextPatternRangeEndpoint.End);
            aroundCaret.MoveEndpointByUnit(TextPatternRangeEndpoint.Start, TextUnit.Character, -text.Length - 2);
            var expected = WriteBackService.NormalizeForCompare(text);
            return expected.Length > 0 && WriteBackService.NormalizeForCompare(aroundCaret.GetText(-1))
                .EndsWith(expected, StringComparison.Ordinal);
        }
        catch (Exception ex) when (UiaEditor.IsProviderError(ex)) { return false; }
    }

    /// <summary>
    /// 强制把 UIA 客户端的初始化移出关键路径——否则第一次 FromPoint 会
    /// 加载整套 UIA COM 栈(1-2 秒)，用户的第一次选区只能干等。
    /// </summary>
    public static void Warmup()
    {
        try { _ = AutomationElement.RootElement.Current.ProcessId; }
        catch { }
    }

    /// <summary>触发门控(UI 线程)使用的语义化「可读文本」判断。
    /// 向上走 6 层——Tailwind 风格的页面(Qwen AI 等)会在命中元素和 Document
    /// 之间叠 4 层以上匿名 Group 容器，走得太浅会把真正的文本目标拒掉；
    /// 网页还会覆盖光标形状，使 I-beam 判断不可靠。</summary>
    public static bool LooksTextual(ScreenPoint point)
    {
        // 拖动刚结束时 Chromium 的 FromPoint 回复既慢又不稳定——最多探测 3
        // 次再拒绝(之前一次失手就会让第一次之后的每个选区都失败)
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                var element = AutomationElement.FromPoint(new System.Windows.Point(point.X, point.Y));
                for (var level = 0; level < 6 && element is not null; level++)
                {
                    var ct = element.Current.ControlType;
                    if (ct == ControlType.Document || ct == ControlType.Edit) return true;
                    element = TreeWalker.ControlViewWalker.GetParent(element);
                }
            }
            catch { }
            if (attempt < 2) Thread.Sleep(60); // 最后一次尝试后不再等待
        }
        return false;
    }

    private static UiaSelection? Snapshot(TextPattern pattern, AutomationElement element, string process, long hwnd)
    {
        TextPatternRange[] ranges;
        string text;
        try
        {
            ranges = pattern.GetSelection();
            if (ranges.Length == 0)
                return AttachSource(element, process, hwnd, "", [], UiaEditor.RangeReadOnly(pattern.DocumentRange), false);
            text = string.Join("\n", ranges.Select(r => r.GetText(-1)));
        }
        catch (Exception ex) when (UiaEditor.IsProviderError(ex))
        {
            // 控件仍在但尚未提供选区时保留编辑区身份，后续可用真实焦点选区复核。
            return AttachSource(element, process, hwnd, "", [], null, false);
        }
        var readOnly = UiaEditor.SelectionReadOnly(ranges.Select(UiaEditor.RangeReadOnly));
        var rects = new List<System.Windows.Rect>();
        var exact = ranges.Length == 1 && text.Length > 0;
        try
        {
            foreach (var r in ranges) rects.AddRange(r.GetBoundingRectangles());
        }
        catch (Exception ex) when (UiaEditor.IsProviderError(ex))
        {
            // 坐标失效不能抹掉已取到的原文，也不能拼接一次不完整的快照。
            return AttachSource(element, process, hwnd, text, [], readOnly, false);
        }
        if (text.Length == 0 && rects.Count > 0)
        {
            // 有些 Chromium 页面只给矩形。1–2 像素宽的光标不能用于重建文本。
            var real = rects.Where(r => r.Width > 4).ToList();
            if (real.Count > 0) text = RebuildFromVisibleLines(pattern, real);
        }
        return AttachSource(element, process, hwnd, text, rects, readOnly, exact);
    }

    private static UiaSelection? AttachSource(AutomationElement element, string process, long hwnd, string text,
        IReadOnlyList<System.Windows.Rect> rects, bool? readOnly, bool exact)
    {
        var access = UiaEditor.Access(element, readOnly, process);
        if (text.Length == 0 && access == EditorAccess.ReadOnly && !UiaEditor.CanReceiveInput(element)) return null;
        var id = TryRuntimeId(element);
        // 几何重建、多选和无控件标识的文本可以翻译，但不能据此推断将要被替换的范围。
        var writable = access == EditorAccess.Writable && exact && id is { Length: > 0 } && hwnd != 0;
        return new UiaSelection(text, rects, hwnd, id, writable)
        {
            IsUnverifiedEditor = access != EditorAccess.ReadOnly && !writable,
            HasReadOnlyRange = readOnly is true,
        };
    }

    /// <summary>
    /// 一行渲染文本中被选区矩形覆盖的部分；该行完全未被选中时返回 null。
    /// 矩形与行的 y 重叠按较小高度的 40% 判定，避免渗入相邻行的矩形
    /// 把那一行也算进来；x 方向与行框求交，再按比例映射为字符下标
    /// (CJK 字形宽度接近等宽，误差控制在一两个字符以内)。
    /// </summary>
    internal static string? SliceLine(System.Windows.Rect lineRect, string lineText, IReadOnlyList<System.Windows.Rect> selRects)
    {
        if (string.IsNullOrEmpty(lineText) || lineRect.Width <= 0) return null;
        // v206：一个 TextRange 可能把 Monaco 的无障碍说明跨行返回，却只提供
        // 覆盖整个编辑器的单个行框；此时按宽度切字符会把说明误当成真实选区。
        if (lineText.IndexOfAny('\r', '\n') >= 0) return null;

        double covL = double.MaxValue, covR = double.MinValue;
        foreach (var sr in selRects)
        {
            var yOverlap = Math.Min(sr.Bottom, lineRect.Bottom) - Math.Max(sr.Y, lineRect.Y);
            if (yOverlap <= Math.Min(sr.Height, lineRect.Height) * 0.4) continue;
            covL = Math.Min(covL, Math.Max(sr.X, lineRect.X));
            covR = Math.Max(covR, Math.Min(sr.Right, lineRect.Right));
        }
        if (covL >= covR) return null; // 该行未被选中

        var start = (int)Math.Round((covL - lineRect.X) / lineRect.Width * lineText.Length);
        var end = (int)Math.Ceiling((covR - lineRect.X) / lineRect.Width * lineText.Length);
        start = Math.Clamp(start, 0, lineText.Length);
        end = Math.Clamp(end, 0, lineText.Length);
        if (end <= start) return null;
        return lineText.Substring(start, end - start);
    }

    private static string RebuildFromVisibleLines(TextPattern pattern, List<System.Windows.Rect> selRects)
    {
        try
        {
            var lines = pattern.GetVisibleRanges();
            if (lines.Length == 0) return string.Empty;
            var pieces = new List<(double y, string text)>();
            foreach (var line in lines)
            {
                var lineText = line.GetText(-1);
                if (string.IsNullOrEmpty(lineText)) continue;
                var lineRects = line.GetBoundingRectangles();
                if (lineRects.Length == 0) continue;
                var lr = lineRects[0];
                if (lr.IsEmpty || lr.Width <= 0) continue;

                var slice = SliceLine(lr, lineText, selRects);
                if (string.IsNullOrEmpty(slice)) continue;
                pieces.Add((lr.Y, slice));
            }
            if (pieces.Count == 0) return string.Empty;
            if (WindowsSelectionCapture.DebugEnabled)
            {
                WindowsSelectionCapture.Diag($"line-rebuild: rects={selRects.Count} pieces={pieces.Count}");
            }
            pieces.Sort((a, b) => a.y.CompareTo(b.y));
            return string.Join("\n", pieces.Select(p => p.text));
        }
        catch { return string.Empty; }
    }
}
