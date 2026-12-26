using System.Text.RegularExpressions;
using System.Windows;
using FastTranslation.Core;

namespace FastTranslation.Platform.Windows;

internal sealed record PdfLineStart(string Text, Rect Bounds, double DocumentTop, bool IsBlockTail = false);
internal sealed record PdfTextBlock(string Text, Rect Bounds, bool HasSideFragment = false, Rect? LastLineBounds = null)
{
    public PdfLineStart? SelectedStart { get; init; }
}
internal readonly record struct PdfDrag(ScreenPoint Start, ScreenPoint End);
internal sealed record PdfPageLayout(Rect Bounds, IReadOnlyList<PdfTextBlock> Blocks)
{
    public IReadOnlyList<PdfOptionGrid> InlineChoices { get; init; } = [];
}

internal static partial class PdfSelectionText
{
    // 仅在拖选端点与版面逐字核实后复原选项或跨页行首。复制不进入此流程。
    internal static string Prepare(string raw, IReadOnlyList<PdfPageLayout> pages, PdfDrag? drag = null)
    {
        if (pages.Count == 0) return raw;
        if (!raw.Contains('\n'))
        {
            string?[] single = [raw];
            if (drag is { } title) PdfReverseSelection.Restore(single, pages, title, null);
            return single[0]!;
        }
        if (drag is { } range && PdfOptionSelection.Resolve(raw, pages, range) is { } options) return options;
        var lines = raw.ReplaceLineEndings("\n").Split('\n');
        var notes = pages.Select(RepeatedNotes).ToArray();
        PdfPageLayout? beforeBreak = null;
        for (var i = 0; i + 1 < pages.Count; i++)
        {
            var boundary = SharedBoundary(pages[i], pages[i + 1]);
            if (boundary is not null)
            {
                if (RemoveBoundary(lines, boundary, notes[i]) == 1) beforeBreak = pages[i];
            }
            else RemoveRunningFooter(lines, pages[i], pages[i + 1], notes[i], drag);
        }
        if (drag is { } reverse) PdfReverseSelection.Restore(lines, pages, reverse, beforeBreak);

        var bodies = pages.SelectMany((page, index) => page.Blocks
            .Where(block => block.Bounds.Width >= page.Bounds.Width * 0.45)
            .Select(block => (Compact(block.Text), block.HasSideFragment ? notes[index] : null))).ToArray();
        JoinWrappedText(lines, bodies);
        for (var i = 0; i < pages.Count; i++)
            RemoveInterleavedNotes(lines, pages[i], notes[i]);
        return string.Join(raw.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n",
            lines.Where(line => line is not null));
    }

    // 常规版式：相邻两页都出现的页眉和带连续页码的同名页脚。
    private static string? SharedBoundary(PdfPageLayout page, PdfPageLayout next)
    {
        var header = Margin(next, top: true);
        if (!header.Any(char.IsLetter) || Compact(header) != Compact(Margin(page, top: true))) return null;
        var footer = Margin(page, top: false);
        var first = NumberedFooter().Match(footer);
        var second = NumberedFooter().Match(Margin(next, top: false));
        if (!first.Success || !second.Success || !first.Groups[1].Value.Any(char.IsLetter)
            || Compact(first.Groups[1].Value) != Compact(second.Groups[1].Value)) return null;
        var culture = System.Globalization.CultureInfo.InvariantCulture;
        return int.Parse(first.Groups[2].Value, culture) + 1 == int.Parse(second.Groups[2].Value, culture)
            ? footer + "\n" + header : null;
    }

    private static string Margin(PdfPageLayout page, bool top) =>
        string.Join(" ", page.Blocks.Where(block => top
                ? block.Bounds.Bottom <= page.Bounds.Top + page.Bounds.Height * 0.06
                : block.Bounds.Top >= page.Bounds.Bottom - page.Bounds.Height * 0.06)
            .Select(block => block.Text.Trim())).Trim();

    [GeneratedRegex(@"^(.+?)\s+([0-9]{1,6})$", RegexOptions.NonBacktracking)]
    private static partial Regex NumberedFooter();

    [GeneratedRegex("[0-9]+", RegexOptions.NonBacktracking)]
    private static partial Regex Numbers();

    [GeneratedRegex(@"^([0-9]{1,6})\s+(.+)$", RegexOptions.NonBacktracking)]
    private static partial Regex LeadingPageNumber();

    // 无页眉的双面排版：页码可能在标题前后，且阅读器可能把下页的页脚排在其正文之前。
    // 除连续编号外，要求被选中的前后两段文字恰好落在相邻页的正文末尾和开头。
    private static void RemoveRunningFooter(string?[] lines, PdfPageLayout page, PdfPageLayout next,
        HashSet<string> notes, PdfDrag? drag)
    {
        var first = RunningFooter(page);
        var second = RunningFooter(next);
        if (first is null || second is null || first.Value.Number + 1 != second.Value.Number
            || first.Value.Title != second.Value.Title) return;

        var last = BodyEdge(page, firstLine: false);
        var head = BodyEdge(next, firstLine: true);
        if (last is null || head is null) return;
        var edges = (Compact(last.Text), Compact(head.Text));
        var start = RemoveBoundary(lines, first.Value.Text, notes, edges)
            ?? RemoveBoundary(lines, second.Value.Text, notes, edges);
        if (start == 1 && drag is { } range && lines[0] is { } line)
            lines[0] = RestoreLineStart(line, last, range);
    }

    private const double FooterStart = 0.90;

    private static (string Text, string Title, int Number)? RunningFooter(PdfPageLayout page)
    {
        var blocks = page.Blocks.Where(b => b.Bounds.Top >= page.Bounds.Top + page.Bounds.Height * FooterStart
            && b.Bounds.Bottom <= page.Bounds.Bottom).ToArray();
        if (blocks.Length is < 1 or > 2) return null;
        if (blocks.Length == 2 && !SameRow(blocks[0].Bounds, blocks[1].Bounds)) return null;
        var text = string.Join(" ", blocks.Select(b => b.Text.Trim()));
        var match = NumberedFooter().Match(text);
        var trailing = match.Success;
        if (!trailing) match = LeadingPageNumber().Match(text);
        if (!match.Success) return null;
        var title = Compact(match.Groups[trailing ? 1 : 2].Value);
        if (title.Count(char.IsLetter) < 3) return null;
        var number = int.Parse(match.Groups[trailing ? 2 : 1].Value, System.Globalization.CultureInfo.InvariantCulture);
        return (text, title, number);
    }

    private static bool SameRow(Rect left, Rect right) =>
        Math.Min(left.Bottom, right.Bottom) > Math.Max(left.Top, right.Top);

    private static PdfTextBlock? BodyEdge(PdfPageLayout page, bool firstLine)
    {
        var body = page.Blocks.Where(b => b.Bounds.Top < page.Bounds.Top + page.Bounds.Height * FooterStart
            && b.Bounds.Width >= page.Bounds.Width * 0.35);
        return firstLine ? body.MinBy(b => b.Bounds.Top) : body.MaxBy(b => b.Bounds.Bottom);
    }

    internal static bool MayMissInitial(string text) =>
        text.Length >= 16 && char.IsAsciiLetterLower(text[0]) && char.IsWhiteSpace(text[1]);

    // Edge 反拖到行首左侧时，偶尔从第二个字母开始复制。仅恢复紧邻已核实分页的完整行。
    private static string RestoreLineStart(string line, PdfTextBlock last, PdfDrag drag)
    {
        if (!MayMissInitial(line) || drag.Start.Y <= drag.End.Y || last.LastLineBounds is not { } row
            || drag.End.Y < row.Top || drag.End.Y > row.Bottom) return line;
        var margin = row.Left - drag.End.X;
        if (margin <= 0 || margin > Math.Min(row.Height, row.Width * 0.035)) return line;
        var body = last.Text.TrimEnd();
        var suffix = line.TrimEnd();
        var index = body.Length - suffix.Length - 1;
        if (index < 0 || !body.EndsWith(suffix, StringComparison.Ordinal)
            || !char.IsAsciiLetter(body[index]) || (index > 0 && !char.IsWhiteSpace(body[index - 1]))) return line;
        return body[index] + line;
    }

    private static bool MatchesEdges(string before, string after, (string Last, string First) edges)
    {
        var left = Compact(before);
        var right = Compact(after);
        return left.Length >= 6 && right.Length >= 6 && left.Any(char.IsLetter) && right.Any(char.IsLetter)
            && edges.Last.EndsWith(left[Math.Max(0, left.Length - 16)..], StringComparison.Ordinal)
            && edges.First.StartsWith(right[..Math.Min(16, right.Length)], StringComparison.Ordinal);
    }

    // Edge 将右栏参考编号集中到页尾。完整匹配分页位置且前后均有正文才移除。
    private static int? RemoveBoundary(string?[] lines, string boundary, HashSet<string> notes,
        (string Last, string First)? edges = null)
    {
        var key = Compact(boundary);
        for (var i = 1; i < lines.Length - 1; i++)
        {
            if (lines[i] is not { Length: > 0 } line || line.TrimStart().FirstOrDefault() != key[0]) continue;
            var end = i;
            var match = string.Empty;
            while (end < lines.Length - 1 && match.Length < key.Length)
            {
                match += Compact(lines[end++] ?? string.Empty);
                if (!key.StartsWith(match, StringComparison.Ordinal)) break;
            }
            if (match != key) continue;
            // 忽略版式空白时不能把两个单元格中的 1 和 4 识别成页码 14。
            var digits = Numbers().Matches(string.Join("\n", lines[i..end])).Select(m => m.Value);
            if (!digits.SequenceEqual(Numbers().Matches(boundary).Select(m => m.Value))) continue;
            var start = i;
            // 短编号可能也是表格最后一格，不能仅因紧挨页脚而删除。仅长格式的双重索引会成组移到页末。
            while (start > 0 && lines[start - 1] is { } prior && prior.Contains('/')
                && notes.Contains(Compact(prior))) start--;
            if (start == 0 || string.IsNullOrWhiteSpace(lines[start - 1]) || string.IsNullOrWhiteSpace(lines[end])) continue;
            if (edges is { } context && !MatchesEdges(lines[start - 1]!, lines[end]!, context)) continue;
            Array.Clear(lines, start, end - start);
            return start;
        }
        return null;
    }

    // 同一页的右栏至少有两条不同编号、相同结构的来源标注，才将其视为旁注。
    private static HashSet<string> RepeatedNotes(PdfPageLayout page)
    {
        var right = page.Bounds.Left + page.Bounds.Width * 0.75;
        return page.Blocks.Where(b => b.HasSideFragment || (b.Bounds.Left >= right
                && b.Bounds.Right <= page.Bounds.Right && b.Bounds.Width <= page.Bounds.Width * 0.22))
            .SelectMany(b => b.Text.ReplaceLineEndings("\n").Split('\n'))
            .Select(line => SideReference().Match(line.TrimEnd()))
            .Where(m => m.Success)
            .GroupBy(m => (m.Groups[1].Value, m.Groups[2].Value))
            .Select(group => group.Select(m => Compact(m.Value)).ToHashSet(StringComparer.Ordinal))
            .Where(group => group.Count >= 2)
            .SelectMany(group => group)
            .ToHashSet(StringComparer.Ordinal);
    }

    [GeneratedRegex(@"(?:^|[ \t])(\p{L}{1,12})[ ]*[0-9]{1,6}[ ]*[·•][ ]*[0-9]{1,6}(?:[ ]*/[ ]*(\p{L}{1,12})[ ]*[0-9]{1,6})?$",
        RegexOptions.NonBacktracking)]
    internal static partial Regex SideReference();

    // Chrome 常把右栏附在题干末尾，Edge 则把它放在题干与答案之间的独立行。
    // 只凭编号样式不能删：两侧原文还须在同一个版面位置夹住这条旁注。
    private static void RemoveInterleavedNotes(string?[] lines, PdfPageLayout page, HashSet<string> notes)
    {
        if (notes.Count == 0) return;
        for (var i = 0; i + 1 < lines.Length; i++)
        {
            if (lines[i] is not { } line) continue;
            var marker = SideReference().Match(line.TrimEnd());
            if (!marker.Success) continue;
            var note = Compact(marker.Value);
            if (!notes.Contains(note)) continue;
            // 软换行合并后正文留在末行，前面被合并的槽位为 null。真实空行仍是边界。
            var next = Array.FindIndex(lines, i + 1, text => text is not null);
            if (next < 0) break;
            var prefix = line[..marker.Index].TrimEnd();
            var previous = prefix.Length > 0 ? prefix : i > 0 ? lines[i - 1] : null;
            if (previous is null || !IsVerifiedNote(page, Compact(previous), note, Compact(lines[next]!))) continue;
            lines[i] = prefix.Length == 0 ? null : prefix;
        }
    }

    private static bool IsVerifiedNote(PdfPageLayout page, string before, string note, string after)
    {
        const int contextLength = 12;
        var left = before[Math.Max(0, before.Length - contextLength)..];
        var right = after[..Math.Min(after.Length, contextLength)];
        if (left.Length < 4 || right.Length < 4 || !left.Any(char.IsLetter) || !right.Any(char.IsLetter))
            return false;
        var blocks = page.Blocks;
        for (var i = 0; i < blocks.Count; i++)
        {
            var block = blocks[i];
            if (block.HasSideFragment && Compact(block.Text).Contains(left + note + right, StringComparison.Ordinal))
                return true;
            if (i == 0 || i + 1 == blocks.Count || block.Bounds.Left < page.Bounds.Left + page.Bounds.Width * 0.75
                || Compact(block.Text) != note) continue;
            var prior = blocks[i - 1];
            var next = blocks[i + 1];
            if (SameRow(prior.Bounds, block.Bounds) && prior.Bounds.Right < block.Bounds.Left
                && next.Bounds.Top >= block.Bounds.Bottom && next.Bounds.Left < block.Bounds.Left
                && Compact(prior.Text).EndsWith(left, StringComparison.Ordinal)
                && Compact(next.Text).StartsWith(right, StringComparison.Ordinal)) return true;
        }
        return false;
    }

    private static void JoinWrappedText(string?[] lines, (string Text, HashSet<string>? Notes)[] bodies)
    {
        for (var i = 0; i + 1 < lines.Length; i++)
        {
            if (lines[i] is not { } left || lines[i + 1] is not { } right) continue;
            left = left.TrimEnd();
            right = right.TrimStart();
            var marker = SideReference().Match(left);
            var note = marker.Success ? Compact(marker.Value) : null;
            var prefix = marker.Success ? left[..marker.Index].TrimEnd() : left;
            if (prefix.Length == 0 || right.Length == 0 || !IsHan(prefix[^1]) || !IsHan(right[0])) continue;

            // 两侧片段必须在同一正文块中相邻。分栏、标题和不同单元格不能只凭换行拼接。
            var seam = Compact(left[Math.Max(0, prefix.Length - 10)..] + right[..Math.Min(10, right.Length)]);
            if (!bodies.Any(body => (note is null || body.Notes?.Contains(note) == true)
                && body.Text.Contains(seam, StringComparison.Ordinal))) continue;
            lines[i] = null;
            lines[i + 1] = prefix + right;
        }
    }

    internal static bool IsHan(char ch) => ch is >= '\u3400' and <= '\u9FFF';
    internal static string Compact(string value) => new(value.Where(c => !char.IsWhiteSpace(c)).ToArray());
}
