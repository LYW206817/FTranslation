using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Text;
using FastTranslation.Core;

namespace FastTranslation.Platform.Windows;

public sealed partial class UiaSelectionReader
{
    // 多个 WebContentsView 可铺满同一窗口。系统的命中测试有时只返回没有任何子节点的背景文档。
    // 只从前台焦点沿父链找正文，不枚举窗口内其他文档、标签页或用户输入框。
    private static bool CanCheckWebLayer(AutomationElement hit, UiaSelection? selection) =>
        selection is null or { Text.Length: 0, IsBlocked: false, IsWritable: false, IsUnverifiedEditor: false }
        && IsWebRoot(hit) && TreeWalker.RawViewWalker.GetFirstChild(hit) is null;

    private static bool IsWebRoot(AutomationElement element)
    {
        var info = element.Current;
        return info.ControlType == ControlType.Document && info.FrameworkId == "Chrome"
            && info.AutomationId == "RootWebArea" && info.IsEnabled && !info.IsOffscreen;
    }

    private static UiaSelection ReadAtWebLayer(AutomationElement hit, long hwnd, int[] hitId, ScreenPoint point,
        bool requireTextTarget)
    {
        if (NativeMethods.GetForegroundWindow() != (nint)hwnd) return Blocked;
        var focus = AutomationElement.FocusedElement;
        if (focus is null) return Unsupported;
        var result = ReadPairedWebDocument(hit, focus, hwnd, hitId, point, requireTextTarget);
        return NativeMethods.GetForegroundWindow() == (nint)hwnd ? result : Blocked;
    }

    internal static UiaSelection ReadPairedWebDocument(AutomationElement hit, AutomationElement focus,
        long hwnd, int[] hitId, ScreenPoint point, bool requireTextTarget)
    {
        var pid = WindowPrivilege.ProcessId(hwnd);
        if (pid == 0 || hit.Current.ProcessId != pid || focus.Current.ProcessId != pid
            || !focus.Current.HasKeyboardFocus || focus.Current.IsOffscreen || !focus.Current.IsEnabled) return Unsupported;
        if (UiaEditor.IsProtected(focus, out var owner)) return Protected;
        if (owner != hwnd) return Blocked;
        if (FindBrowserPdfBody(focus, out var document) is not null || document is null
            || !IsWebRoot(document) || document.Current.ProcessId != pid
            || !SameSurface(hit.Current.BoundingRectangle, document.Current.BoundingRectangle, point)) return Unsupported;

        // 即使源窗口未换，切换内容视图也必须使这次读取失效。
        var selection = ReadFocusedRange(document, hwnd, hitId, point, requireTextTarget);
        if (selection is null) return Unsupported;
        if (selection.IsBlocked) return selection;
        return focus.Current.HasKeyboardFocus ? selection : Blocked;
    }

    internal static bool SameSurface(Rect hit, Rect document, ScreenPoint point)
    {
        // 不同渲染层在分数 DPI 下可以相差一个物理像素。并排分栏与局部浮窗不参与补读。
        const double tolerance = 1;
        return hit.Contains(point.X, point.Y) && document.Contains(point.X, point.Y)
            && Math.Abs(hit.Left - document.Left) <= tolerance && Math.Abs(hit.Right - document.Right) <= tolerance
            && Math.Abs(hit.Top - document.Top) <= tolerance && Math.Abs(hit.Bottom - document.Bottom) <= tolerance;
    }

    private static UiaSelection? ReadFocusedRange(AutomationElement document, long hwnd, int[] hitId, ScreenPoint? point,
        bool requireTextTarget)
    {
        if (TryRuntimeId(document) is not { Length: > 0 } docId || WriteBackService.RuntimeIdEquals(hitId, docId)
            || UiaEditor.RootWindow(document) != hwnd
            || !document.TryGetCurrentPattern(TextPattern.Pattern, out var value) || value is not TextPattern pattern)
            return null;

        // 文档已确定而选区尚未生成时，记住两层身份。点击只复核这对文档，不向背景层发送 Ctrl+C。
        var pending = new UiaSelection("", [], hwnd, docId, false)
            { ReadOnlyHitRuntimeId = hitId, RequiresRangeRetry = requireTextTarget };
        var ranges = pattern.GetSelection();
        if (ranges.Length == 0) return pending;
        if (ranges is not [var range]) return null;
        if (range.CompareEndpoints(TextPatternRangeEndpoint.Start, range, TextPatternRangeEndpoint.End) == 0) return pending;
        if (range.GetAttributeValue(TextPattern.IsReadOnlyAttribute) is not true
            || range.GetEnclosingElement() is not { } enclosing) return null;
        if (UiaEditor.IsProtected(enclosing, out var owner)) return Protected;
        if (owner != hwnd || enclosing.Current.ControlType == ControlType.Edit) return null;
        var rectangles = range.GetBoundingRectangles();
        return ReadMatchingRange(pending, point, rectangles, () => range.GetText(-1));
    }

    internal static UiaSelection ReadMatchingRange(UiaSelection pending, ScreenPoint? point, Rect[] rectangles,
        Func<string> readText)
    {
        // 首帧仍是上一处选区时，不取旧文字。继续用同一对身份重试，仍然不匹配则静默拒绝。
        if (point is { } start && !TouchesSelection(start, rectangles)) return pending with { RequiresRangeRetry = true };
        return pending with { Text = readText(), Rects = rectangles, HasReadOnlyRange = true, RequiresRangeRetry = false };
    }
}
