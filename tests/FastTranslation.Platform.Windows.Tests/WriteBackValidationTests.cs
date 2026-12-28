using FastTranslation.Core;
using FastTranslation.Platform.Windows;
using Xunit;

namespace FastTranslation.Platform.Windows.Tests;

public class WriteBackValidationTests
{
    [Theory]
    [InlineData("第一行\r\n第二行", false)]
    [InlineData("a\nb", false)]
    [InlineData("a\tb", false)]
    [InlineData("text\0", false)]
    [InlineData("正常输入🙂", true)]
    public void BrowserTypingUsesVerifiedHostEvenWhenFocusCannotBeReadAgain(string text, bool allowed)
    {
        var host = new BrowserEditRange("before", "source", "after");
        Assert.Equal(allowed, WriteBackService.CanTypeUnicode(host, text));
        Assert.True(WriteBackService.CanTypeUnicode(null, text));
    }

    [Fact]
    public void BrowserSnapshotRequiresCompleteUnchangedContent()
    {
        Assert.Null(BrowserEditRange.FromParts("first second", "first ", "second", " extra"));
        Assert.Null(BrowserEditRange.FromParts("first second", "", "second", ""));
        var atLimit = new string('a', BrowserEditRange.MaxEditorLength - 1);
        Assert.NotNull(BrowserEditRange.FromParts(atLimit + "b", atLimit, "b", ""));
        Assert.Null(BrowserEditRange.FromParts(atLimit + "bc", atLimit, "b", "c"));
    }

    [Fact]
    public void BrowserWriteCapacityIsCheckedBeforeTheFirstBatch()
    {
        var editor = new BrowserEditRange(new string('a', 65000), new string('b', 60), new string('c', 440));
        Assert.False(editor.FitsWrite(new string('x', 200), insert: true));
        Assert.False(editor.FitsWrite(new string('x', 200), insert: false));
        var remaining = new string('x', 34) + "🙂";
        Assert.True(editor.FitsWrite(remaining, insert: true));
        Assert.False(editor.FitsWrite(remaining + "x", insert: true));
        Assert.True(editor.FitsWrite(editor.Selected + remaining, insert: false));
        Assert.False(editor.FitsWrite(editor.Selected + remaining + "x", insert: false));
    }

    [Fact]
    public void MultiParagraphSelectionBelongsToTheFocusedEditableHost()
    {
        var first = new System.Windows.Rect(21, 40, 108, 24);
        var second = new System.Windows.Rect(21, 64, 98, 24);
        var leaf = new UiaSelection("first line", [first], 17, [1], false) { IsUnverifiedEditor = true };
        var host = new UiaSelection("first line\nnext line", [first, second], 17, [2], true);
        Assert.Same(host, UiaSelectionReader.MergeSelection(leaf, host, focusedBrowserEdit: true));
        Assert.Same(host, UiaSelectionReader.MergeSelection(leaf with { Text = "next line", Rects = [second] },
            host, focusedBrowserEdit: true));
        Assert.False(UiaSelectionReader.MergeSelection(leaf, host).IsWritable);
        Assert.False(UiaSelectionReader.MergeSelection(leaf with { HasReadOnlyRange = true }, host, true).IsWritable);
        Assert.False(UiaSelectionReader.MergeSelection(leaf with { Text = "different" }, host, true).IsWritable);
        Assert.False(UiaSelectionReader.MergeSelection(leaf with { Rects = [new(21, 120, 108, 24)] }, host, true).IsWritable);
    }

    [Fact]
    public void BrowserCaretMustBeExactlyAfterTheSameOccurrenceInAnUnchangedEditor()
    {
        var selection = new BrowserEditRange("hello\n", "hello", " world");
        Assert.True(selection.IsEnd(new("hello\nhello", "", " world")));
        Assert.False(selection.IsEnd(new("hello", "", "\nhello world")));
        Assert.False(selection.IsEnd(new("hello\nhello ", "", "world")));
        Assert.False(selection.IsEnd(new("hello\nhello", " ", "world")));
        Assert.False(selection.IsEnd(new("hello\nhello", "", " changed")));
        Assert.False(selection.IsEnd(new("hello hello", "", " world")));
        Assert.False(selection.IsEnd(new("", "", "hello\nhello world")));
    }

    [Fact]
    public void BrowserWriteMustChangeTheRequestedSiteAndPreserveBothSides()
    {
        var selection = new BrowserEditRange("你好\n", "hello", " world");
        Assert.True(selection.MatchesWrite("你好\n你好 world", "你好", insert: false));
        Assert.True(selection.MatchesWrite("你好\nhello你好 world", "你好", insert: true));
        Assert.False(selection.MatchesWrite("你好\nhello world", "你好", insert: false));
        Assert.False(selection.MatchesWrite("你好\n你好 world", "你好", insert: true));
        Assert.False(selection.MatchesWrite("你好\n你好", "你好", insert: false));
        Assert.True(selection.MatchesWrite("你好\n第一段\n第二段 world", "第一段\r\n\r\n第二段", insert: false));
        Assert.False(selection.MatchesWrite("你好\n第一段第二段 world", "第一段\n\n第二段", insert: false));
        Assert.True(selection.CanContinueTyping(new("你好\nhello第一段", "", " world"), "第一段", insert: true));
        Assert.True(selection.CanContinueTyping(new("你好\n第一段", "", " world"), "第一段", insert: false));
        Assert.False(selection.CanContinueTyping(new("你好\n第一", "", "段 world"), "第一段", insert: false));
        Assert.False(selection.CanContinueTyping(new("你好\n第一段", " ", "world"), "第一段", insert: false));
    }

    [Theory]
    [InlineData("hello world", "hello  world")]     // 空白折叠
    [InlineData("a\r\nb", "a b")]                  // 换行读回时变成空格
    [InlineData("  trim me  ", "trim me")]
    [InlineData("你好\u200B世界", "你好世界")]        // 零宽字符被丢弃
    public void NormalizeForCompare_EquatesReadBackNoise(string captured, string reread)
    {
        Assert.Equal(
            WriteBackService.NormalizeForCompare(captured),
            WriteBackService.NormalizeForCompare(reread));
    }

    [Fact]
    public void NormalizeForCompare_KeepsRealDifferences()
    {
        Assert.NotEqual(
            WriteBackService.NormalizeForCompare("hello"),
            WriteBackService.NormalizeForCompare("hallo"));
    }

    [Theory]
    [InlineData(true, false, true, false, false, null)] // 单行输入框，只有 ValuePattern
    [InlineData(false, true, true, false, null, false)] // 原生富文档，只有选区属性
    [InlineData(false, false, true, true, null, false)] // Chromium contenteditable
    [InlineData(true, false, true, true, false, false)]
    [InlineData(false, true, true, true, false, false)] // 显式允许编辑的浏览器文档
    public void WritableEditorRequiresControlOrSelectionEvidence(bool edit, bool document, bool focusable,
        bool browser, bool? valueReadOnly, bool? rangeReadOnly)
    {
        Assert.Equal(EditorAccess.Writable,
            UiaEditor.Classify(edit, document, focusable, browser, valueReadOnly, rangeReadOnly));
    }

    [Theory]
    [InlineData(true, false, true, true, false)]
    [InlineData(true, false, false, false, true)]
    [InlineData(false, true, true, true, false)] // 页面转报内部编辑器的选区
    [InlineData(false, true, true, null, false)]
    [InlineData(false, true, false, null, true)]
    [InlineData(false, false, false, null, null)]
    public void ReadOnlyControlOrRangeCannotInheritWriteAccess(bool edit, bool document, bool browser,
        bool? valueReadOnly, bool? rangeReadOnly)
    {
        Assert.Equal(EditorAccess.ReadOnly,
            UiaEditor.Classify(edit, document, true, browser, valueReadOnly, rangeReadOnly));
    }

    [Fact]
    public void MissingEditorAttributesKeepDisabledActions()
    {
        Assert.Equal(EditorAccess.Unverified, UiaEditor.Classify(true, false, true, false, null, null));
        Assert.Equal(EditorAccess.Unverified, UiaEditor.Classify(false, true, true, false, null, null));
        Assert.Equal(EditorAccess.Unverified, UiaEditor.Classify(false, false, false, true, null, false));
        Assert.Equal(EditorAccess.Unverified, UiaEditor.Classify(true, false, false, false, null, false));
        Assert.Equal(EditorAccess.ReadOnly, UiaEditor.Classify(false, false, false, true, null, true));
    }

    [Fact]
    public void ClipboardRecoveryRequiresOriginalWindowEditorAndMatchingLiveSelection()
    {
        var original = CapturedSelection.Failed(new(30, 40), "editor", 10) with
        {
            SourceElementRuntimeId = [42, 1], IsUnverifiedEditor = true,
        };
        var copy = original with { Method = CaptureMethod.ClipboardFallback, Text = "Earth", SourceElementRuntimeId = null };
        var live = new CapturedSelection("Earth", [], new(100, 100), CaptureMethod.UiAutomation,
            "editor", 10, [42, 1], true);
        var restored = WindowsSelectionCapture.ResolveEditorCopy(original, copy, live);
        Assert.True(restored.CanWriteBack);
        Assert.Equal(original.Anchor, restored.Anchor);
        Assert.Equal(CaptureMethod.UiAutomation, restored.Method);
        Assert.False(copy.CanWriteBack);
        foreach (var invalid in new[]
        {
            live with { SourceWindowHandle = 11 }, live with { SourceElementRuntimeId = [42, 2] },
            live with { SourceElementRuntimeId = null }, live with { Text = "Mars" },
            live with { Method = CaptureMethod.ClipboardFallback }, CapturedSelection.Empty(default),
        })
            Assert.Empty(WindowsSelectionCapture.ResolveEditorCopy(original, copy, invalid).Text);
        Assert.Empty(WindowsSelectionCapture.ResolveEditorCopy(original with { SourceElementRuntimeId = null }, copy, live).Text);
    }

    [Fact]
    public void EditorCopyUsesConfirmedReadOnlyStateAndKeepsUncertainSelectionDisabled()
    {
        var original = CapturedSelection.Failed(default, "editor", 10) with
            { SourceElementRuntimeId = [2], IsUnverifiedEditor = true };
        var copy = original with { Method = CaptureMethod.ClipboardFallback, Text = "Earth", SourceElementRuntimeId = null };
        var locked = original with { Text = "Earth", IsUnverifiedEditor = false };
        var confirmed = WindowsSelectionCapture.ResolveEditorCopy(original, copy, locked);
        Assert.Equal("Earth", confirmed.Text);
        Assert.False(confirmed.IsUnverifiedEditor);
        Assert.False(confirmed.CanWriteBack);
        var pending = WindowsSelectionCapture.ResolveEditorCopy(original, copy, original);
        Assert.Equal("Earth", pending.Text);
        Assert.True(pending.IsUnverifiedEditor);
        Assert.False(pending.CanWriteBack);
    }

    [Fact]
    public void MatchingWindowAndLocationCannotProveMissingEditorIdentity()
    {
        var empty = CapturedSelection.Failed(new(30, 40), "editor", 10);
        var live = empty with { SourceElementRuntimeId = [2], Text = "Earth", IsWritable = true };
        Assert.False(WindowsSelectionCapture.MatchesOriginal(empty, live));
        var pending = empty with { IsUnverifiedEditor = true, Text = live.Text };
        Assert.False(WindowsSelectionCapture.MatchesOriginal(pending, live));
        Assert.True(WindowsSelectionCapture.MatchesOriginal(pending with { SourceElementRuntimeId = [2] }, live));
    }

    [Fact]
    public void DragAcrossWindowsUsesTheOriginalWindowAndPoint()
    {
        var drag = new RawMouseSnapshot
        {
            DownWindowHandle = 21, SourceWindowHandle = 22,
            DownPoint = new(20, 100), UpPoint = new(320, 100),
        };
        Assert.Equal((21L, drag.DownPoint), WindowsSelectionCapture.GestureTarget(drag, drag: true));
        Assert.Equal((22L, drag.UpPoint), WindowsSelectionCapture.GestureTarget(drag, drag: false));
    }

    [Fact]
    public void ClipboardRejectsUnrelatedEditorEvenIfItsSelectionIsIdentical()
    {
        var source = new CapturedSelection("Earth", [], default, CaptureMethod.UiAutomation,
            "editor", 12, [1, 2], false) { IsUnverifiedEditor = true };
        var current = source with { IsUnverifiedEditor = false, IsWritable = true };
        Assert.True(WindowsSelectionCapture.CanCopyFrom(source, current));
        Assert.False(WindowsSelectionCapture.CanCopyFrom(source, current with { SourceElementRuntimeId = [1, 3] }));
        Assert.False(WindowsSelectionCapture.CanCopyFrom(source, current with { SourceWindowHandle = 13 }));
        Assert.False(WindowsSelectionCapture.CanCopyFrom(source, CapturedSelection.Empty(default)));
        var missing = CapturedSelection.Failed(default, "editor", 12);
        Assert.False(WindowsSelectionCapture.CanCopyFrom(missing, current));
        Assert.False(WindowsSelectionCapture.CanCopyFrom(missing, source));
    }

    [Fact]
    public void ReaderWithoutTextRetainsClipboardFallbackButNeverGrantsWriteAccess()
    {
        var reader = CapturedSelection.Failed(default, "msedge", 11) with { SourceElementRuntimeId = [7] };
        var focus = reader with { Anchor = new(10, 10) };
        var copy = reader with { Text = "PDF line", Method = CaptureMethod.ClipboardFallback, SourceElementRuntimeId = null };
        var result = WindowsSelectionCapture.ResolveEditorCopy(reader, copy, focus);
        Assert.Equal(copy.Text, result.Text);
        Assert.False(result.CanWriteBack);
        Assert.False(result.IsUnverifiedEditor);
        Assert.Empty(WindowsSelectionCapture.ResolveEditorCopy(reader, copy, focus with { SourceElementRuntimeId = [8] }).Text);
        Assert.False(WindowsSelectionCapture.CanCopyFrom(reader with { SourceElementRuntimeId = null }, focus));
    }

    [Fact]
    public void WarmupRetryRejectsAnotherControlOrAnUnidentifiedSource()
    {
        var first = new UiaSelection("", [], 22, [9], false) { IsUnverifiedEditor = true };
        var ready = first with { Text = "Earth", IsWritable = true, IsUnverifiedEditor = false };
        Assert.True(UiaSelectionReader.SameElement(first, ready));
        Assert.False(UiaSelectionReader.SameElement(first, ready with { RuntimeId = [8] }));
        Assert.False(UiaSelectionReader.SameElement(first, ready with { SourceWindowHandle = 23 }));
        Assert.False(UiaSelectionReader.SameElement(first with { RuntimeId = null }, ready));
    }

    [Fact]
    public void AnyProtectedRangeBlocksWritingRegardlessOfSelectionOrder()
    {
        Assert.True(UiaEditor.SelectionReadOnly([false, true]));
        Assert.True(UiaEditor.SelectionReadOnly([true, null, false]));
        Assert.False(UiaEditor.SelectionReadOnly([false, false]));
        Assert.Null(UiaEditor.SelectionReadOnly([null]));
        var leaf = new UiaSelection("Earth", [], 7, [1], false) { HasReadOnlyRange = true };
        var parent = new UiaSelection("Earth", [], 7, [2], true);
        Assert.False(UiaSelectionReader.MergeSelection(leaf, parent).IsWritable);
    }

    [Fact]
    public void ValueOnlyHostPreservesSelectedLeafWithoutGrantingWriteAccess()
    {
        var leaf = new UiaSelection("Earth", [new System.Windows.Rect(2, 4, 60, 10)], 7, [1], false);
        var host = new UiaSelection("", [], 7, [2], false) { IsUnverifiedEditor = true };
        var result = UiaSelectionReader.MergeSelection(leaf, host);
        Assert.Equal(leaf.Text, result.Text);
        Assert.Equal(leaf.Rects, result.Rects);
        Assert.Equal(host.RuntimeId, result.RuntimeId);
        Assert.False(result.IsWritable);
        Assert.True(result.IsUnverifiedEditor);
    }

    [Fact]
    public void SelectionCannotMoveToAnotherOccurrenceOfTheSameWord()
    {
        var original = new ScreenRect(200, 180, 49, 18);
        Assert.True(WriteBackService.SameSelectionBounds([original], [new(201, 180, 49, 18)]));
        Assert.False(WriteBackService.SameSelectionBounds([original], [new(320, 180, 49, 18)]));
        var first = new CapturedSelection("Earth", [original], default, CaptureMethod.UiAutomation, "editor", 17, [2], false)
            { IsUnverifiedEditor = true };
        var next = first with { Rects = [new(320, 180, 49, 18)], IsWritable = true, IsUnverifiedEditor = false };
        Assert.False(WindowsSelectionCapture.MatchesOriginal(first, next));
        Assert.False(WindowsSelectionCapture.MatchesOriginal(first, next with { Rects = [] }));
        Assert.False(WindowsSelectionCapture.MatchesOriginal(first, first with { SourceWindowHandle = 18 }));
        Assert.False(WindowsSelectionCapture.MatchesOriginal(first, first with { Text = "Mars" }));
    }

    [Fact]
    public void RuntimeIdEquals_ComparesElementIdentity()
    {
        Assert.True(WriteBackService.RuntimeIdEquals(new[] { 42, 1, 0 }, new[] { 42, 1, 0 }));
        Assert.False(WriteBackService.RuntimeIdEquals(new[] { 42, 1, 0 }, new[] { 42, 2, 0 }));
        Assert.False(WriteBackService.RuntimeIdEquals(new[] { 42, 1 }, new[] { 42, 1, 0 }));
        Assert.True(WriteBackService.RuntimeIdEquals(Array.Empty<int>(), Array.Empty<int>()));
    }
}
