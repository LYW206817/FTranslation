using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using FastTranslation.Core;

namespace FastTranslation.Platform.Windows;

/// <summary>仅为多行 PDF 或 Edge 反选标题的翻译读取局部版面。缺少可靠证据时沿用原始选区。</summary>
internal static class BrowserPdfLayout
{
    private static int _reading;

    internal static async Task<CapturedSelection> PrepareTranslationAsync(
        CapturedSelection selection, ScreenPoint? dragStart, CancellationToken cancellationToken)
    {
        if (selection.SourceProcessName is not ("chrome" or "msedge") || selection.Text.Length > 32_768)
            return selection;
        if (!selection.Text.Contains('\n') && !(selection.SourceProcessName == "msedge" && dragStart is { } start
            && PdfReverseSelection.FirstLine(selection.Text, new(start, selection.Anchor)) is not null)) return selection;

        // 跨进程 UIA 调用不能强行取消。慢提供程序最多占用一个后台任务，后续操作不排队。
        if (Interlocked.Exchange(ref _reading, 1) != 0) return selection;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(600);
        var token = budget.Token;
        var pending = Task.Run(() =>
        {
            try { return ReadLayout(selection, dragStart, token); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception) { return selection; } // 窗口消失、辅助功能不可用或树已失效
            finally { Volatile.Write(ref _reading, 0); }
        }, CancellationToken.None);
        try { return await pending.WaitAsync(token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return selection; }
    }

    private static CapturedSelection ReadLayout(CapturedSelection selection, ScreenPoint? dragStart, CancellationToken cancellationToken)
    {
        var window = (IntPtr)selection.SourceWindowHandle;
        var anchor = selection.Anchor;
        if (window == IntPtr.Zero || NativeMethods.GetForegroundWindow() != window
            || NativeMethods.GetAncestor(NativeExtensions.Win32WindowFromPoint(anchor), 2) != window)
            return selection;
        NativeMethods.GetWindowThreadProcessId(window, out var pid);
        var hit = AutomationElement.FromPoint(new Point(anchor.X, anchor.Y));
        if (hit.Current.ProcessId != pid || UiaSelectionReader.FindBrowserPdfBody(hit) is not { } body)
            return selection;

        PdfDrag? drag = dragStart is { } start && NativeMethods.GetAncestor(NativeExtensions.Win32WindowFromPoint(start), 2) == window
            ? new(start, anchor) : null;
        var text = PrepareText(body, selection.Text, anchor, drag, cancellationToken);
        if (text == selection.Text || NativeMethods.GetForegroundWindow() != window) return selection;
        return selection with { Text = text };
    }

    internal static string PrepareText(AutomationElement body, string raw, ScreenPoint anchor,
        PdfDrag? drag, CancellationToken cancellationToken)
    {
        var sample = drag.HasValue ? PdfSelectionText.Compact(raw) : null;
        var checkLine = drag is { } range && range.Start.Y > range.End.Y && PdfSelectionText.MayMissInitial(raw);
        var pages = NearbyPages(body, anchor, sample, checkLine, PdfReverseSelection.FirstLine(raw, drag), cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        return PdfSelectionText.Prepare(raw, pages, drag);
    }

    private static PdfPageLayout[] NearbyPages(
        AutomationElement body, ScreenPoint anchor, string? sample, bool checkLine, string? firstLine,
        CancellationToken cancellationToken)
    {
        var request = new CacheRequest();
        request.Add(AutomationElement.BoundingRectangleProperty);
        request.Add(AutomationElement.NameProperty);
        using var scope = request.Activate();
        var pages = body.FindAll(TreeScope.Children, OfType(ControlType.Group)).Cast<AutomationElement>().ToArray();
        var labels = pages.Select(p => (p.Cached.Name, p.Cached.BoundingRectangle)).ToArray();
        var currentPage = ReaderPageNumber(body);
        var line = currentPage.HasValue ? firstLine : null;
        var top = line is null ? 0 : body.Current.BoundingRectangle.Top;
        return NearbyIndexes(labels, anchor, currentPage)
            .Select(i => ReadPage(pages[i], sample, checkLine ? anchor : null, line, top, cancellationToken)).ToArray();
    }

    private static PropertyCondition OfType(ControlType type) => new(AutomationElement.ControlTypeProperty, type);

    // Edge 缩放时，离文档起点越远，UIA 报告的页框偏移越大。只读同一 PDF 工具栏的页码，
    // 用于限制候选页；不能用页码或 UIA 选区替代浏览器的真实复制内容。
    private static int? ReaderPageNumber(AutomationElement body)
    {
        var walker = TreeWalker.ControlViewWalker;
        if (walker.GetParent(body) is not { } host || walker.GetParent(host) is not { } reader) return null;
        var toolbar = reader.FindFirst(TreeScope.Children, OfType(ControlType.ToolBar));
        var editor = toolbar?.FindFirst(TreeScope.Children,
            new PropertyCondition(AutomationElement.AutomationIdProperty, "pageselector"));
        if (editor?.TryGetCurrentPattern(ValuePattern.Pattern, out var pattern) == true
            && pattern is ValuePattern value
            && int.TryParse(value.Current.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var number)
            && number > 0) return number;
        return null;
    }

    internal static int[] NearbyIndexes((string Name, Rect Box)[] pages, ScreenPoint anchor, int? currentPage)
    {
        if (currentPage is { } number)
        {
            var digits = number.ToString(CultureInfo.InvariantCulture);
            var index = Array.FindIndex(pages, p => p.Name == $"第 {digits} 页"
                || p.Name.Equals($"Page {digits}", StringComparison.OrdinalIgnoreCase));
            if (index >= 0)
            {
                var first = Math.Max(0, index - 1);
                return Enumerable.Range(first, Math.Min(pages.Length, index + 2) - first).ToArray();
            }
        }
        return Enumerable.Range(0, pages.Length).Where(i => IsNearby(pages[i].Box, anchor))
            .OrderBy(i => pages[i].Box.Top).Take(3).ToArray();
    }

    private static bool IsNearby(Rect bounds, ScreenPoint anchor) =>
        bounds is { Width: > 0, Height: > 0 }
        && anchor.X >= bounds.Left && anchor.X <= bounds.Right
        && Math.Abs(bounds.Top + bounds.Height / 2 - anchor.Y) <= bounds.Height * 1.5;

    private static PdfPageLayout ReadPage(AutomationElement page, string? sample, ScreenPoint? lineEnd, string? firstLine, double top,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var bounds = page.Cached.BoundingRectangle;
        var blocks = new List<PdfTextBlock>();
        var choices = new List<PdfOptionGrid>();
        var elements = page.FindAll(TreeScope.Children, new OrCondition(OfType(ControlType.Text), OfType(ControlType.Hyperlink)));
        foreach (AutomationElement element in elements)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var box = element.Cached.BoundingRectangle;
            var text = element.Cached.Name;
            if (box.IsEmpty || string.IsNullOrWhiteSpace(text)) continue;
            var embedded = box.Width > bounds.Width * 0.7
                && PdfSelectionText.SideReference().IsMatch(text.Split('\n', 2)[0].TrimEnd())
                && HasRightFragment(element, bounds);
            var lastLine = lineEnd is { } point && point.Y >= box.Top && point.Y <= box.Bottom
                && box.Width >= bounds.Width * 0.35 ? LastLine(element) : null;
            blocks.Add(new(text, box, embedded, lastLine)
            {
                SelectedStart = firstLine is null ? null : PdfReverseSelection.Locate(element, text, box, firstLine, top)
            });
            if (sample is not null && box.Width > bounds.Width * 0.45)
                choices.AddRange(PdfOptionSelection.InlineGrids(text, sample, label => Locate(element, label, cancellationToken)));
        }
        return new(bounds, blocks) { InlineChoices = choices };
    }

    // 悬挂缩进使段首比末行更靠左。行首误差只与实际末行比较，不以整段矩形代替。
    private static Rect? LastLine(AutomationElement element)
    {
        if (!element.TryGetCurrentPattern(TextPattern.Pattern, out var value) || value is not TextPattern text)
            return null;
        var rows = text.DocumentRange.GetBoundingRectangles();
        return rows.Length > 0 ? rows[^1] : null;
    }

    private static Rect? Locate(AutomationElement element, string label, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!element.TryGetCurrentPattern(TextPattern.Pattern, out var pattern) || pattern is not TextPattern text)
            return null;
        var range = text.DocumentRange.FindText(label, backward: false, ignoreCase: false);
        return range?.GetBoundingRectangles() is [var rect] ? rect : null;
    }

    // Chromium 有时把正文和窄右栏放在同一个文本节点里，不能只看节点整体宽度。
    private static bool HasRightFragment(AutomationElement element, Rect page) =>
        element.TryGetCurrentPattern(TextPattern.Pattern, out var value) && value is TextPattern text
        && text.DocumentRange.GetBoundingRectangles().Any(r =>
            r.Left >= page.Left + page.Width * 0.75 && r.Width > 0 && r.Width < page.Width * 0.22);
}
