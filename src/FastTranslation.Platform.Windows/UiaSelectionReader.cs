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
    internal CaptureEmptyReason? Failure { get; init; }
    internal bool HasReadOnlyRange { get; init; }
    internal int[]? ReadOnlyHitRuntimeId { get; init; }
    internal bool RequiresRangeRetry { get; init; }
}

/// <summary>
/// T10：UIA 选区读取器。M0 的经验都固化在这里：
/// - 一次遍历同时快照文本和矩形(Chromium 会重建自己的树，再次读取会返回 Empty)
/// - 浅层优先，复杂网页沿命中路径查同一文档，编辑区单独核验输入宿主
/// - 默认预热重试预算 400ms，未读到文字时只允许对可核验的原控件使用剪贴板兜底
/// </summary>
public sealed partial class UiaSelectionReader
{
    // Agent 的 Markdown 列表、折叠块和嵌套 WebView 会产生多层 Group。只延长只读文档搜索，
    // 不扩大写回范围，也不越过编辑控件或密码检查。
    private const int DocumentDepth = 48;
    private readonly int _timeoutMs;
    private readonly int _warmupRetries;

    public UiaSelectionReader(int timeoutMs = 400, int warmupRetries = 3)
    {
        _timeoutMs = timeoutMs;
        _warmupRetries = warmupRetries;
    }

    public UiaSelection? ReadAt(ScreenPoint point, string? sourceProcessName = null) =>
        ReadTarget(point, sourceProcessName, 0, focused: false) is { Text.Length: > 0 } selection ? selection : null;

    internal UiaSelection? ReadTarget(ScreenPoint point, string? process, long sourceWindow, bool focused,
        bool requireTextTarget = false, bool preferDocument = false, CancellationToken cancellationToken = default)
    {
        var deadline = Environment.TickCount64 + _timeoutMs;
        UiaSelection? editor = null;
        UiaSelection? origin = null;
        var textTarget = !requireTextTarget;
        var stale = false;
        var allowPendingDocument = !preferDocument;
        for (var attempt = 0; attempt <= _warmupRetries; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (focused && NativeMethods.GetForegroundWindow() != (nint)sourceWindow) return null;
                var hit = focused ? AutomationElement.FocusedElement
                    : AutomationElement.FromPoint(new System.Windows.Point(point.X, point.Y));
                // 内置 PDF 能把高亮错报到另一行，不能从它的父级恢复写回。
                if (hit is null) return Blocked with { Failure = CaptureEmptyReason.Unsupported };
                if (UiaEditor.IsProtected(hit, out var owner)) return Protected;
                var hwnd = focused ? owner : UiaEditor.RootWindow(NativeExtensions.Win32WindowFromPoint(point));
                if (!MatchesWindow(owner, hwnd, sourceWindow)) return Blocked;
                var pdf = FindBrowserPdfBody(hit, out var webDocument);
                var anchor = ReadOnlyAnchor(pdf ?? hit, hwnd);
                if (origin is not null && !SameElement(origin, anchor)) return Blocked;
                origin ??= anchor;
                if (pdf is not null) return anchor;
                var name = process ?? ForegroundInfo.ProcessNameOf(hwnd);
                var selection = ReadSelectionAt(hit, webDocument, point, hwnd, name, anchor.RuntimeId, focused,
                    preferDocument, requireTextTarget);
                preferDocument |= selection?.ReadOnlyHitRuntimeId is not null;
                // 50ms 的 UIA 预热间隔也可能换框。先锁定首次命中和编辑宿主，不能采用后来出现的新控件。
                if (selection is { IsBlocked: true }) return selection;
                if (editor is not null && selection is not null && !SameElement(editor, selection)) return Blocked;
                // 非文本光标不能直接信任祖先残留的旧选区。浏览器首帧可能仍报告旧矩形，保持身份重试。
                // 热键只认前台焦点，传入点是显示用占位位置，不能拿它否决副屏或非居中的真实选区。
                if (selection is { Text.Length: > 0 } && (focused || MatchesGesture(selection, point, requireTextTarget, hit)))
                    return selection;
                if (!textTarget && (selection?.ReadOnlyHitRuntimeId is not null || LooksTextual(hit))) textTarget = true;
                stale |= selection is { Text.Length: > 0 } or { RequiresRangeRetry: true };
                // 光标已确认的只读文档可先弹条。热键没有后续点击，必须在这里完成预热。
                if (!focused && allowPendingDocument && textTarget && !stale && selection?.ReadOnlyHitRuntimeId is not null)
                    return selection;
                editor ??= selection;
            }
            catch (Exception ex) when (UiaEditor.IsProviderError(ex)) { /* UIA 正在重建，预算内重试 */ }
            if (attempt == _warmupRetries || Environment.TickCount64 >= deadline) break;
            Thread.Sleep(50);
        }
        if (stale) return Blocked;
        if (!textTarget) return Blocked with { Failure = CaptureEmptyReason.Unsupported };
        return editor ?? (focused ? null : FocusedEditorAt(point, sourceWindow, process)) ?? origin;
    }

    private static UiaSelection? ReadSelectionAt(AutomationElement hit, AutomationElement? webDocument,
        ScreenPoint point, long hwnd, string process, int[]? hitId, bool focused, bool preferDocument, bool requireTextTarget)
    {
        var selection = preferDocument ? null : ReadElement(hit, process, hwnd);
        if (hitId is not { Length: > 0 }) return selection;
        if (focused)
        {
            // 热键的命中点是占位坐标。只沿已经校验过的焦点父链补读深层正文。
            if (webDocument is null || !IsWebRoot(webDocument) || !ShouldReadDocument(selection, webDocument))
                return selection;
            var range = ReadFocusedRange(webDocument, hwnd, hitId, null, false);
            return PreferCompleteSelection(selection, range, null) ?? Unsupported;
        }

        if (CanCheckWebLayer(hit, selection))
            return ReadAtWebLayer(hit, hwnd, hitId, point, requireTextTarget);

        if (!ShouldReadDocument(selection, webDocument)) return selection;
        var document = ReadDocumentAt(hit, webDocument, point, hwnd, process, hitId);
        return PreferCompleteSelection(selection, document, point);
    }

    internal static bool MatchesWindow(long owner, long current, long expected) =>
        owner != 0 && owner == current && (expected == 0 || owner == expected);

    private static readonly UiaSelection Blocked = new("", [], 0, null, false) { IsBlocked = true };
    private static readonly UiaSelection Protected = Blocked with { Failure = CaptureEmptyReason.Protected };
    private static readonly UiaSelection Unsupported = Blocked with { Failure = CaptureEmptyReason.Unsupported };

    private static bool ShouldReadDocument(UiaSelection? selection, AutomationElement? document) =>
        selection is null || document is not null && selection is
            { IsBlocked: false, IsWritable: false, IsUnverifiedEditor: false, Text.Length: > 0, Rects.Count: > 0 }
            && !WriteBackService.RuntimeIdEquals(selection.RuntimeId ?? [], TryRuntimeId(document) ?? []);

    // Chromium 文本子节点有时只返回被选中的第一段。只有同一文档的更完整选区确实包含
    // 这段文字、覆盖原矩形且贴着手势时才采用。文档补读始终只读，不参与模拟复制。
    internal static UiaSelection? PreferCompleteSelection(UiaSelection? part, UiaSelection? document, ScreenPoint? point)
    {
        if (document is { IsBlocked: true } || part is null) return document;
        if (document is not { IsBlocked: false, IsWritable: false, IsUnverifiedEditor: false,
                ReadOnlyHitRuntimeId.Length: > 0, RuntimeId.Length: > 0 }
            || part.IsBlocked || part.IsWritable || part.IsUnverifiedEditor || part.Text.Length == 0 || part.Rects.Count == 0
            || part.SourceWindowHandle == 0 || part.SourceWindowHandle != document.SourceWindowHandle
            || document.Text.Length <= part.Text.Length || !document.Text.Contains(part.Text, StringComparison.Ordinal)
            || point is { } start && (!TouchesSelection(start, document.Rects) || !TouchesSelection(start, part.Rects)))
            return part;
        return part.Rects.All(rect => rect.Width > 0 && rect.Height > 0
            && document.Rects.Any(line => line.IntersectsWith(rect))) ? document : part;
    }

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
            if (focus is null || UiaEditor.RootWindow(focus) != hwnd) return Blocked;
            if (UiaEditor.IsProtected(focus)) return Protected;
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
            if (UiaEditor.IsProtected(focus)) return Protected;
            if (FindBrowserPdfBody(focus) is not null) return null;
            var found = ReadElement(focus, process ?? ForegroundInfo.ProcessNameOf(hwnd), hwnd);
            if (found is { IsBlocked: true }) return found;
            if (found is not ({ IsWritable: true } or { IsUnverifiedEditor: true })) return null;
            return NativeMethods.GetForegroundWindow() == (nint)hwnd ? found : null;
        }
        catch (Exception ex) when (UiaEditor.IsProviderError(ex)) { return null; }
    }

    // 某些桌面 WebView 的文本子节点不提供选区，只有深层文档提供。沿原命中路径找最近文档，
    // 不遍历兄弟控件，不拿同一窗口里另一个编辑框的焦点替代原文，也不授予新的写回资格。
    private static AutomationElement? FindDocument(AutomationElement hit)
    {
        var element = hit;
        for (var level = 0; level < DocumentDepth && element is not null; level++)
        {
            var type = element.Current.ControlType;
            if (type == ControlType.Edit || type == ControlType.Window || IsNonTextControl(type)) return null;
            if (type == ControlType.Document) return element;
            element = TreeWalker.ControlViewWalker.GetParent(element);
        }
        return null;
    }

    private static UiaSelection? ReadDocumentAt(AutomationElement hit, AutomationElement? webDocument, ScreenPoint point,
        long hwnd, string process, int[] hitId)
    {
        // Chromium 的 PDF 识别已经走过文档路径，复用同一次命中。其它提供程序只在浅层没有选区时查找。
        var element = hit.Current.FrameworkId == "Chrome" ? webDocument : FindDocument(hit);
        if (element is null || !element.Current.BoundingRectangle.Contains(point.X, point.Y)
            || UiaEditor.RootWindow(element) != hwnd || UiaEditor.IsProtected(element)
            || webDocument is null && FindBrowserPdfBody(element) is not null
            || !element.TryGetCurrentPattern(TextPattern.Pattern, out var value) || value is not TextPattern pattern)
            return null;
        var document = Snapshot(pattern, element, process, hwnd);
        if (document is not { IsWritable: false, IsUnverifiedEditor: false, RuntimeId.Length: > 0 }) return null;
        // 文档可能到点击时才提供选区。即使读空也保留两层身份，后续只允许读取相交的只读范围。
        return PendingDocument(document, hitId);
    }

    internal static UiaSelection PendingDocument(UiaSelection document, int[] hitId)
    {
        // 选区尚未生成时，Chromium 可能只报告插入光标。它不是选区边界，不能用来否决稍后出现的真实范围。
        var onlyCaret = document.Text.Length == 0 && document.Rects.All(r => r.Width <= 2);
        return document with { ReadOnlyHitRuntimeId = hitId, Rects = onlyCaret ? [] : document.Rects };
    }

    private static bool MatchesGesture(UiaSelection selection, ScreenPoint point, bool requireTextTarget, AutomationElement hit)
    {
        if (selection.ReadOnlyHitRuntimeId is not null) return TouchesSelection(point, selection.Rects);
        if (!requireTextTarget && (hit.Current.FrameworkId != "Chrome" || selection.Rects.Count == 0)) return true;
        return selection.Rects.Count != 0 ? TouchesSelection(point, selection.Rects) : LooksTextual(hit);
    }

    internal static bool TouchesSelection(ScreenPoint point, IReadOnlyList<System.Windows.Rect> rectangles)
    {
        // 按下点在字符间隙或单词边缘时，浏览器会将矩形吸附到字形边界。兼容正选和反选。
        foreach (var rect in rectangles)
        {
            if (rect.IsEmpty || rect.Width <= 0 || rect.Height <= 0) continue;
            var gap = Math.Clamp(rect.Height / 3, 3, 14);
            if (point.X >= rect.Left - gap && point.X <= rect.Right + gap
                && point.Y >= rect.Top - gap && point.Y <= rect.Bottom + gap) return true;
        }
        return false;
    }

    internal static UiaSelection? ReadElement(AutomationElement hit, string process, long hwnd)
    {
        UiaSelection? leaf = null;
        var element = hit;
        var depth = 6;
        for (var level = 0; level < depth && element is not null; level++)
        {
            if (element.Current.IsPassword) return Protected;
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

    internal static AutomationElement? FindBrowserPdfBody(AutomationElement? element) =>
        FindBrowserPdfBody(element, out _);

    private static AutomationElement? FindBrowserPdfBody(AutomationElement? element, out AutomationElement? webDocument)
    {
        webDocument = null;
        if (element is null || element.Current.FrameworkId != "Chrome") return null;

        var allowDocument = true;
        var walker = TreeWalker.ControlViewWalker;
        for (var level = 0; level < DocumentDepth && element is not null; level++, element = walker.GetParent(element))
        {
            var type = element.Current.ControlType;
            if (type == ControlType.Window) return null;
            if (type == ControlType.Edit || IsNonTextControl(type)) allowDocument = false;
            if (type != ControlType.Document) continue;
            if (allowDocument) webDocument = element;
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

    /// <summary>后台判断命中节点是否代表文本。只用于读空时决定是否保留操作入口。</summary>
    public static bool LooksTextual(ScreenPoint point)
    {
        try
        {
            var hit = AutomationElement.FromPoint(new System.Windows.Point(point.X, point.Y));
            return hit is not null && !UiaEditor.IsProtected(hit) && LooksTextual(hit);
        }
        catch (Exception ex) when (UiaEditor.IsProviderError(ex)) { return false; }
    }

    private static bool LooksTextual(AutomationElement element)
    {
        for (var level = 0; level < DocumentDepth && element is not null; level++)
        {
            var type = element.Current.ControlType;
            if (type == ControlType.Text || type == ControlType.Edit || type == ControlType.Document) return true;
            if (type == ControlType.Window || IsNonTextControl(type)) return false;
            element = TreeWalker.ControlViewWalker.GetParent(element);
        }
        return false;
    }

    private static bool IsNonTextControl(ControlType type) =>
        type == ControlType.Button || type == ControlType.ScrollBar || type == ControlType.TitleBar
        || type == ControlType.Thumb || type == ControlType.MenuItem;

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
