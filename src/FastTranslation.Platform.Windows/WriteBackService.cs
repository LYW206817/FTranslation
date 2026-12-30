using System.Runtime.InteropServices;
using System.Windows.Automation;
using System.Windows.Automation.Text;
using FastTranslation.Core;

namespace FastTranslation.Platform.Windows;

/// <summary>
/// T13：替换式写回，采用 M0 验证过的三重校验：
/// 1. 前台窗口仍然是源窗口(绝不能让第三个应用收到粘贴)
/// 2. 当前键盘焦点仍属于保存了选区的 UIA 元素
/// 3. 选区归一化后的文本仍与捕获时一致
/// 纯文本允许临时粘贴；剪贴板不可暂存时使用 Unicode 输入，校验失败则交由界面提示。
/// 终端/只读/管理员窗口在上游就被拒绝。
/// </summary>
public sealed class WriteBackService : IWriteBack
{
    private const int UnicodeBatchLength = 128;
    private readonly UiaSelectionReader _reader;
    private readonly Action<string>? _log;

    private readonly IWriteBackInput _input;

    public WriteBackService(UiaSelectionReader reader, Action<string>? log = null)
        : this(reader, new WriteBackInput(), log) { }

    internal WriteBackService(UiaSelectionReader reader, IWriteBackInput input, Action<string>? log)
    {
        _reader = reader;
        _input = input;
        _log = log;
    }

    private sealed record Editor(AutomationElement Element, TextPattern Pattern, TextPatternRange Range);
    private sealed record Destination(CapturedSelection Source, TextPatternRange? Caret, BrowserEditRange? Browser)
    {
        internal bool Insert => Caret is not null;
    }

    public Task<WriteBackOutcome> ReplaceAsync(CapturedSelection source, string replacement, CancellationToken cancellationToken) =>
        WriteAsync(source, replacement, false, cancellationToken);

    public Task<WriteBackOutcome> InsertAsync(CapturedSelection source, string text, CancellationToken cancellationToken) =>
        WriteAsync(source, text, true, cancellationToken);

    private async Task<WriteBackOutcome> WriteAsync(CapturedSelection source, string text, bool insert,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(text)) return WriteBackOutcome.Failed;
        if (!CanVerifySource(source)) return WriteBackOutcome.AbortedValidation;
        // 等到共用锁后再校验选区，折叠、粘贴与回读在同一次持锁区间。
        await ClipboardService.OperationGate.WaitAsync(cancellationToken);
        try
        {
            if (!IsForeground(source)) return WriteBackOutcome.AbortedForeground;
            var editor = OriginalRange(source);
            if (editor is null) return WriteBackOutcome.AbortedValidation;
            // Chromium 的编辑宿主也可能是 Group。缺少完整快照时禁止退回普通控件的后缀校验。
            BrowserEditRange? browser = null;
            if (BrowserEditRange.IsChromium(editor.Element))
            {
                browser = BrowserEditRange.Read(editor.Element, editor.Pattern, editor.Range);
                if (browser is null || !browser.FitsWrite(text, insert)) return WriteBackOutcome.NotApplicable;
                if (browser.Selected != source.Text) return WriteBackOutcome.AbortedValidation;
            }
            if (!insert && source.Text == text && editor.Range.GetText(-1) == text)
                return WriteBackOutcome.Replaced;
            var destination = new Destination(source, insert ? EndOf(editor.Range) : null, browser);
            if (insert && await CollapseAsync(destination, cancellationToken) is { } failure) return failure;
            var outcome = await PasteOrTypeAsync(destination, text, cancellationToken);
            if (outcome != WriteBackOutcome.Replaced)
            {
                _log?.Invoke("write-back stopped: " + outcome);
                return outcome;
            }
            if (!await VerifyLandedAsync(destination, text, cancellationToken)) return WriteBackOutcome.Failed;
            return insert ? WriteBackOutcome.Inserted : WriteBackOutcome.Replaced;
        }
        catch (Exception ex) when (UiaEditor.IsProviderError(ex))
        {
            Diag("write-back: UIA selection unavailable");
            return WriteBackOutcome.AbortedValidation;
        }
        finally { ClipboardService.OperationGate.Release(); }
    }

    private bool IsForeground(CapturedSelection source) => _input.Foreground == (nint)source.SourceWindowHandle
        && (source.SourceProcessId == 0 || WindowPrivilege.ProcessId(source.SourceWindowHandle) == source.SourceProcessId);

    private static TextPatternRange EndOf(TextPatternRange selection)
    {
        var end = selection.Clone();
        end.MoveEndpointByRange(TextPatternRangeEndpoint.Start, selection, TextPatternRangeEndpoint.End);
        return end;
    }

    private async Task<WriteBackOutcome?> CollapseAsync(Destination destination, CancellationToken cancellationToken)
    {
        // Chromium 在文末调用退化范围的 Select 有时回到文首。交给编辑器折叠，再验证逻辑末尾。
        var source = destination.Source;
        if (destination.Browser is not null || !TrySelectCaret(destination.Caret!))
        {
            if (ValidateInputTarget(destination with { Caret = null }) is { } failure) return failure;
            cancellationToken.ThrowIfCancellationRequested();
            if (_input.Send([KeyInput(0x27, true), KeyInput(0x27, false)]) != 2) return WriteBackOutcome.Failed;
        }
        // 浏览器异步更新辅助功能树。只等原位置出现，不重复按键，也不重新选择已变化的文本。
        for (var attempt = 0; attempt < 8; attempt++)
        {
            if (attempt > 0) await Task.Delay(35, cancellationToken);
            if (!IsForeground(source)) return WriteBackOutcome.AbortedForeground;
            var current = ReadFocusedRange(source);
            if (current is null) return WriteBackOutcome.AbortedValidation;
            if (IsExpectedCaret(destination, current)) return null;
            if (current.Range.GetText(-1) != source.Text) break;
        }
        return WriteBackOutcome.AbortedValidation;
    }

    private async Task<WriteBackOutcome> PasteOrTypeAsync(
        Destination destination, string text, CancellationToken cancellationToken)
    {
        ClipboardService.TemporaryClipboardText? temporary = null;
        try
        {
            if (ValidateInputTarget(destination) is { } beforeStage) return beforeStage;

            temporary = ClipboardService.TryStageText(text);
            if (temporary is null)
            {
                return await TryUnicodeTypeAsync(destination, text, cancellationToken);
            }

            // 目标程序需要时间看到 OLE 数据；等待期间外部复制或切窗会使原来的粘贴计划失效。
            await Task.Delay(60, cancellationToken);
            if (ValidateInputTarget(destination) is { } afterStage) return afterStage;
            if (!temporary.IsCurrent)
            {
                return WriteBackOutcome.AbortedValidation;
            }

            var keys = new[]
            {
                KeyInput(NativeMethods.VK_CONTROL, down: true),
                KeyInput(NativeMethods.VK_V, down: true),
                KeyInput(NativeMethods.VK_V, down: false),
                KeyInput(NativeMethods.VK_CONTROL, down: false),
            };
            cancellationToken.ThrowIfCancellationRequested();
            var sent = _input.Send(keys);
            if (sent == keys.Length) return WriteBackOutcome.Replaced;
            // 部分按键可能已经触发粘贴，继续键入会把同一段译文写两遍。
            if (sent != 0) return WriteBackOutcome.Failed;
            return await TryUnicodeTypeAsync(destination, text, cancellationToken);
        }
        finally
        {
            if (temporary is not null)
            {
                await Task.Delay(400, CancellationToken.None);
                temporary.Restore();
            }
        }
    }

    private async Task<bool> VerifyLandedAsync(Destination destination, string text, CancellationToken cancellationToken)
    {
        var source = destination.Source;
        for (var attempt = 0; attempt < 4; attempt++)
        {
            if (attempt > 0) await Task.Delay(200, cancellationToken);
            if (!IsForeground(source)) return false;
            var target = FindFocusedTarget(source);
            if (target is null) return false;
            try
            {
                if (destination.Browser is { } browser)
                {
                    if (BrowserEditRange.IsFocusedHost(target)
                        && target.TryGetCurrentPattern(TextPattern.Pattern, out var value) && value is TextPattern pattern
                        && browser.MatchesWrite(pattern.DocumentRange.GetText(BrowserEditRange.MaxEditorLength + text.Length + 1),
                            text, destination.Insert)) return true;
                }
                else if (!BrowserEditRange.IsChromium(target) && _reader.ContainsWrittenText(target, text)) return true;
            }
            catch (Exception ex) when (UiaEditor.IsProviderError(ex))
            {
                // 编辑器可能正在重建可访问性树。只复查结果，绝不重发。
            }
        }
        return false;
    }

    private static bool CanVerifySource(CapturedSelection source) =>
        source.CanWriteBack && !SelectionCoordinator.IsClipboardRisky(source.SourceProcessName);

    internal static bool SameText(string original, string current) =>
        current.Length > 0 && string.Equals(NormalizeForCompare(original), NormalizeForCompare(current), StringComparison.Ordinal);

    private Editor? OriginalRange(CapturedSelection source)
    {
        try
        {
            var editor = ReadFocusedRange(source);
            var range = editor?.Range;
            if (range is null || !SameText(source.Text, range.GetText(-1))) return null;
            // 同一文档可能有多个同名词，不能只凭文字相同就覆盖另一处。
            if (source.Rects.Count == 0) return editor;
            var rects = WindowsSelectionCapture.ToScreenRects(range.GetBoundingRectangles());
            return SameSelectionBounds(source.Rects, rects) ? editor : null;
        }
        catch (Exception ex) when (UiaEditor.IsProviderError(ex)) { return null; }
    }

    internal static bool SameSelectionBounds(IReadOnlyList<ScreenRect> original, IReadOnlyList<ScreenRect> current) =>
        original.Count == 0 || current.Count > 0 && SameLocation(original[0], current[0])
            && SameLocation(original[^1], current[^1]);

    private static bool SameLocation(ScreenRect original, ScreenRect current) =>
        Math.Abs(original.X - current.X) <= 2 && Math.Abs(original.Y - current.Y) <= 2
        && Math.Abs(original.Width - current.Width) <= 2 && Math.Abs(original.Height - current.Height) <= 2;

    private AutomationElement? FindFocusedTarget(CapturedSelection source)
    {
        if (source.SourceElementRuntimeId is not { } expected) return null;
        try
        {
            // 选区所在的控件可能失焦后仍保留高亮，锚点匹配不足以确认键盘事件的接收控件。
            var element = _input.Focus;
            if (element is null || UiaEditor.IsProtected(element)) return null;
            for (var level = 0; level < 6 && element is not null; level++)
            {
                if (element.Current.IsPassword || !element.Current.IsEnabled) return null;
                if (RuntimeIdEquals(expected, element.GetRuntimeId())) return element;
                if (element.Current.ControlType == ControlType.Edit) return null;
                element = TreeWalker.ControlViewWalker.GetParent(element);
            }
        }
        catch (Exception error) when (UiaEditor.IsProviderError(error))
        {
            Diag("write-back: focused UIA element unavailable");
        }
        return null;
    }

    private Editor? ReadFocusedRange(CapturedSelection source)
    {
        var target = FindFocusedTarget(source);
        if (target is null || !target.TryGetCurrentPattern(TextPattern.Pattern, out var value)
            || value is not TextPattern pattern) return null;
        return pattern.GetSelection() is [var selection]
            && UiaEditor.Access(target, UiaEditor.RangeReadOnly(selection), source.SourceProcessName) == EditorAccess.Writable
            ? new Editor(target, pattern, selection) : null;
    }

    private static bool TrySelectCaret(TextPatternRange expectedCaret)
    {
        try
        {
            // 双向文本里 Right 是视觉方向，UIA 的范围末尾才是原选区的逻辑末尾。
            expectedCaret.Select();
            return true;
        }
        catch (Exception error) when (error is COMException or ElementNotAvailableException or InvalidOperationException)
        {
            return false;
        }
    }

    private WriteBackOutcome? ValidateInputTarget(Destination destination)
    {
        var source = destination.Source;
        if (!IsForeground(source)) return WriteBackOutcome.AbortedForeground;
        var editor = destination.Insert ? ReadFocusedRange(source) : OriginalRange(source);
        if (editor is null || BrowserEditRange.IsChromium(editor.Element) != (destination.Browser is not null))
            return WriteBackOutcome.AbortedValidation;
        if (destination.Insert)
        {
            if (!IsExpectedCaret(destination, editor)) return WriteBackOutcome.AbortedValidation;
        }
        else if (destination.Browser is { } browser
            && browser != BrowserEditRange.Read(editor.Element, editor.Pattern, editor.Range))
            return WriteBackOutcome.AbortedValidation;
        return IsForeground(source) ? null : WriteBackOutcome.AbortedForeground;
    }

    private static bool IsExpectedCaret(Destination destination, Editor editor)
    {
        var actual = editor.Range;
        if (destination.Browser is { } browser)
            return BrowserEditRange.Read(editor.Element, editor.Pattern, actual) is { } current && browser.IsEnd(current);
        return actual.CompareEndpoints(TextPatternRangeEndpoint.Start, destination.Caret!, TextPatternRangeEndpoint.Start) == 0
            && actual.CompareEndpoints(TextPatternRangeEndpoint.End, destination.Caret!, TextPatternRangeEndpoint.End) == 0;
    }

    private async Task<WriteBackOutcome> TryUnicodeTypeAsync(
        Destination destination, string text, CancellationToken cancellationToken)
    {
        // 以本次写回已验证的宿主为准。临时读不到焦点也绝不能放行聊天框的回车或制表符。
        if (!CanTypeUnicode(destination.Browser, text))
            return WriteBackOutcome.NotApplicable;
        if (ValidateInputTarget(destination) is { } failure) return failure;
        var source = destination.Source;
        for (var offset = 0; offset < text.Length;)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!IsForeground(source)) return WriteBackOutcome.AbortedForeground;
            if (FindFocusedTarget(source) is null) return WriteBackOutcome.AbortedValidation;
            if (offset > 0 && destination.Browser is not null
                && !await CanContinueTypingAsync(destination, text[..offset], cancellationToken))
                return WriteBackOutcome.Failed;

            var length = Math.Min(UnicodeBatchLength, text.Length - offset);
            if (offset + length < text.Length && char.IsSurrogatePair(text, offset + length - 1)) length--;
            var inputs = new NativeMethods.INPUT[length * 2];
            for (var index = 0; index < length; index++)
            {
                var character = text[offset + index];
                inputs[index * 2] = UnicodeKey(character, NativeMethods.KEYEVENTF_UNICODE);
                inputs[index * 2 + 1] = UnicodeKey(character, NativeMethods.KEYEVENTF_UNICODE | NativeMethods.KEYEVENTF_KEYUP);
            }
            if (_input.Send(inputs) != inputs.Length) return WriteBackOutcome.Failed;
            offset += length;
            // 大段文本分批交给 Windows，中间让 Dispatcher 处理输入与取消，避免用户切窗时整段继续发送。
            if (offset < text.Length) await Task.Delay(1, cancellationToken);
        }
        return WriteBackOutcome.Replaced;
    }

    private async Task<bool> CanContinueTypingAsync(Destination destination, string written, CancellationToken cancellationToken)
    {
        // 批次之间同一输入框内也可能发生光标移动。上一批未在原位落下时不能继续输入下一批。
        for (var attempt = 0; attempt < 5; attempt++)
        {
            if (attempt > 0) await Task.Delay(35, cancellationToken);
            if (!IsForeground(destination.Source) || ReadFocusedRange(destination.Source) is not { } editor) return false;
            var range = BrowserEditRange.Read(editor.Element, editor.Pattern, editor.Range);
            if (range is not null && destination.Browser!.CanContinueTyping(range, written, destination.Insert))
                return IsForeground(destination.Source);
        }
        return false;
    }

    internal static bool CanTypeUnicode(BrowserEditRange? browser, string text) =>
        browser is null || !text.Any(char.IsControl);

    private static NativeMethods.INPUT UnicodeKey(char character, uint flags) => new()
    {
        type = NativeMethods.INPUT_KEYBOARD,
        u = new NativeMethods.INPUTUNION { ki = new NativeMethods.KEYBDINPUT { wScan = character, dwFlags = flags } },
    };

    private static NativeMethods.INPUT KeyInput(ushort vk, bool down) => new()
    {
        type = NativeMethods.INPUT_KEYBOARD,
        u = new NativeMethods.INPUTUNION { ki = new NativeMethods.KEYBDINPUT { wVk = vk, dwFlags = down ? 0u : NativeMethods.KEYEVENTF_KEYUP } },
    };

    internal static bool RuntimeIdEquals(int[] a, int[] b)
    {
        if (a.Length != b.Length) return false;
        for (var i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
        return true;
    }

    private static void Diag(string message) => WindowsSelectionCapture.Diag(message);

    internal static string NormalizeForCompare(string text)
    {
        var normalized = TextNormalization.Normalize(text);
        return normalized.Replace("\r", "").Replace("\n", " ").Trim();
    }
}
