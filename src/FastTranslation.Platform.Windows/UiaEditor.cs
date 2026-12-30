using System.Windows.Automation;
using System.Windows.Automation.Text;
using FastTranslation.Core;

namespace FastTranslation.Platform.Windows;

/// <summary>区分可定位的编辑区、尚缺选区证据的编辑区和普通阅读内容。</summary>
internal enum EditorAccess { ReadOnly, Unverified, Writable }

internal static class UiaEditor
{
    // 复杂网页的编辑区和窗口宿主之间可能还有多层布局节点。
    internal const int MaxParentDepth = 24;
    // 原始树比用于查找编辑宿主的控件树更深，还包含页面内的匿名布局节点。
    private const int MaxRawDepth = 64;

    // 密码标记可能只在复合输入框的外壳上。必须在读取任何选区文字前完成检查。
    internal static bool IsProtected(AutomationElement element) => IsProtected(element, out _);

    // 命中浮层可能在校验期间消失。沿同一条原始父链取得实际宿主，不能只凭稍后鼠标底下的窗口认领文字。
    internal static bool IsProtected(AutomationElement element, out long owner)
    {
        owner = 0;
        for (var depth = 0; depth < MaxRawDepth && element is not null; depth++)
        {
            var state = element.Current;
            if (state.IsPassword) return true;
            if (owner == 0 && state.NativeWindowHandle is var handle && handle != 0)
                owner = RootWindow(handle);
            if (state.ControlType == ControlType.Window) return false;
            element = TreeWalker.RawViewWalker.GetParent(element);
        }
        // 未能走完父链时不能证明输入目标安全。
        return element is not null;
    }

    internal static bool CanReceiveInput(AutomationElement element)
    {
        var current = element.Current;
        return current.ControlType != ControlType.Window && (current.IsKeyboardFocusable || current.HasKeyboardFocus);
    }

    internal static bool? RangeReadOnly(TextPatternRange range)
    {
        try
        {
            var attribute = range.GetAttributeValue(TextPattern.IsReadOnlyAttribute);
            if (ReferenceEquals(attribute, TextPattern.MixedAttributeValue)) return true;
            return attribute as bool?;
        }
        catch (Exception ex) when (IsProviderError(ex)) { return null; }
    }

    internal static bool? SelectionReadOnly(IEnumerable<bool?> attributes)
    {
        bool? result = null;
        foreach (var readOnly in attributes)
        {
            if (readOnly is true) return true;
            result ??= readOnly;
        }
        return result;
    }

    internal static EditorAccess Access(AutomationElement element, bool? rangeReadOnly, string process)
    {
        var current = element.Current;
        if (!current.IsEnabled || current.IsPassword || SelectionCoordinator.IsClipboardRisky(process))
            return EditorAccess.ReadOnly;

        var edit = current.ControlType == ControlType.Edit;
        var document = current.ControlType == ControlType.Document;
        bool? valueReadOnly = null;
        try
        {
            if (element.TryGetCurrentPattern(ValuePattern.Pattern, out var value) && value is ValuePattern field)
                valueReadOnly = field.Current.IsReadOnly;
        }
        catch (Exception ex) when (IsProviderError(ex)) { }

        return Classify(edit, document, CanReceiveInput(element), current.FrameworkId == "Chrome",
            valueReadOnly, rangeReadOnly);
    }

    internal static EditorAccess Classify(bool edit, bool document, bool focusable, bool browser,
        bool? valueReadOnly, bool? rangeReadOnly)
    {
        // 网页 Document 即使转报了内部输入框的可写选区，也不是接收输入的控件。
        if (valueReadOnly is true || rangeReadOnly is true) return EditorAccess.ReadOnly;
        if (browser && document && valueReadOnly is not false) return EditorAccess.ReadOnly;
        // 按下位置可能是可编辑区内层文字或 Word 段落。它能证明选区可编辑，不能接收键盘输入。
        if (!focusable) return rangeReadOnly is false && (browser || edit || document)
            ? EditorAccess.Unverified : EditorAccess.ReadOnly;
        if (rangeReadOnly is false || valueReadOnly is false && (edit || document)) return EditorAccess.Writable;
        return edit || document ? EditorAccess.Unverified : EditorAccess.ReadOnly;
    }

    internal static long RootWindow(AutomationElement element)
    {
        // WPF 和浏览器编辑区经常完全没有自身 HWND，沿父级找宿主窗口。
        for (var level = 0; level < MaxParentDepth && element is not null; level++)
        {
            var handle = element.Current.NativeWindowHandle;
            if (handle != 0) return RootWindow(handle);
            element = TreeWalker.ControlViewWalker.GetParent(element);
        }
        return 0;
    }

    internal static long RootWindow(nint handle)
    {
        if (handle == 0) return 0;
        var root = NativeMethods.GetAncestor(handle, 2 /* GA_ROOT */);
        return (root == 0 ? handle : root).ToInt64();
    }

    internal static bool IsProviderError(Exception error) =>
        error is System.Runtime.InteropServices.COMException or ElementNotAvailableException
            or InvalidOperationException or ArgumentException or NotSupportedException;
}
