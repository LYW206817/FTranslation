using System.Windows.Automation;
using System.Windows.Automation.Text;

namespace FastTranslation.Platform.Windows;

/// <summary>Chromium 会在段落末尾重建 UIA 端点。仅在已校验的焦点输入框内核对两侧文本，不保留到会话外。</summary>
internal sealed record BrowserEditRange(string Before, string Selected, string After)
{
    internal const int MaxEditorLength = 65536;

    internal static bool IsChromium(AutomationElement target) => target.Current.FrameworkId == "Chrome";

    internal static bool IsFocusedHost(AutomationElement target) =>
        IsChromium(target) && target.Current.HasKeyboardFocus;

    internal static bool IsFocusedEdit(AutomationElement target) =>
        IsFocusedHost(target) && target.Current.ControlType == ControlType.Edit;

    private bool HasTrailingBreak { get; init; }

    internal static BrowserEditRange? Read(AutomationElement target, TextPattern pattern, TextPatternRange selection)
    {
        if (!IsFocusedHost(target)) return null;
        var document = pattern.DocumentRange;
        var text = document.GetText(MaxEditorLength + 1);
        if (text.Length > MaxEditorLength) return null;
        var before = document.Clone();
        var after = document.Clone();
        before.MoveEndpointByRange(TextPatternRangeEndpoint.End, selection, TextPatternRangeEndpoint.Start);
        after.MoveEndpointByRange(TextPatternRangeEndpoint.Start, selection, TextPatternRangeEndpoint.End);
        var result = FromParts(text, before.GetText(MaxEditorLength), selection.GetText(MaxEditorLength),
            after.GetText(MaxEditorLength));
        if (result is null) return null;
        // 末尾有硬换行时 ProseMirror 会再放一个用于定位光标的 br，UIA 把两者都算进全选。
        if (result.After.Length == 0 && result.Selected.EndsWith("\n\n", StringComparison.Ordinal)
            && target.Current.ClassName.Split(' ').Contains("ProseMirror")
            && selection.GetBoundingRectangles() is [.., { Width: <= 2 }, { Width: <= 2 }])
            return result with { HasTrailingBreak = true };
        return result;
    }

    // 拒绝跨两次 UIA 更新拼出的不完整快照。
    internal static BrowserEditRange? FromParts(string document, string before, string selected, string after) =>
        document.Length <= MaxEditorLength && document == before + selected + after
            ? new BrowserEditRange(before, selected, after) : null;

    // 每批输入后都要重新读取完整范围，必须在移动光标前证明最后一批也可验证。
    internal bool FitsWrite(string text, bool insert) =>
        text.Length <= MaxEditorLength - Before.Length - After.Length - (insert ? Selected.Length : 0);

    private string InsertionPrefix => Before + (HasTrailingBreak ? Selected[..^1] : Selected);

    internal bool IsEnd(BrowserEditRange current) =>
        current.Selected.Length == 0 && current.Before == InsertionPrefix && current.After == (HasTrailingBreak ? "\n" : After);

    internal bool CanContinueTyping(BrowserEditRange current, string written, bool insert) =>
        current.Selected.Length == 0 && current.After == After && current.Before == (insert ? InsertionPrefix : Before) + written;

    internal bool MatchesWrite(string document, string text, bool insert)
    {
        var prefix = insert ? InsertionPrefix : Before;
        if (document == Before + Selected + After) return false;
        var value = text.ReplaceLineEndings("\n");
        if (document == prefix + value + After) return true;
        // ProseMirror 的纯文本粘贴会将连续换行解析为段落，UIA 相邻段落只报告一个换行。
        if (!value.Contains("\n\n", StringComparison.Ordinal)) return false;
        var collapsed = System.Text.RegularExpressions.Regex.Replace(value, "\n{2,}", "\n");
        return document == prefix + collapsed + After;
    }
}
