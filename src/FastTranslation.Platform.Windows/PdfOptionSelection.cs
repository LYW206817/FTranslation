using System.Text.RegularExpressions;
using System.Windows;
using FastTranslation.Core;
using static FastTranslation.Platform.Windows.PdfSelectionText;

namespace FastTranslation.Platform.Windows;

internal sealed record PdfOptionGrid(PdfTextBlock A, PdfTextBlock B, PdfTextBlock C, PdfTextBlock D,
    string NativeText, string? LeftNative = null);

/// <summary>两行两列的选择题。只处理跨整格的拖选，正文、无标号的表格和半句选区不推算。</summary>
internal static partial class PdfOptionSelection
{
    // Chrome 把两列按行写进同一段。逐项查询文字范围，不能按字符数等分含大段留白的行。
    [GeneratedRegex(@"^((?:[0-9]{1,4}[.、]\s*)?A[)）.]\s+.+?)\s+(C[)）.]\s+.+)$", RegexOptions.NonBacktracking)]
    private static partial Regex FirstRow();

    [GeneratedRegex(@"^(B[)）.]\s+.+?)\s+(D[)）.]\s+.+)$", RegexOptions.NonBacktracking)]
    private static partial Regex SecondRow();

    [GeneratedRegex(@"^(?:[0-9]{1,4}[.、]\s*)?([A-D])[)）.]\s+\S", RegexOptions.NonBacktracking)]
    private static partial Regex Label();

    internal static IEnumerable<PdfOptionGrid> InlineGrids(
        string text, string selection, Func<string, Rect?> locate)
    {
        if (!text.Contains('\n') || !text.Contains('A') || !text.Contains('D')) yield break;
        var lines = text.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.TrimEntries);
        for (var i = 0; i + 1 < lines.Length; i++)
        {
            var top = FirstRow().Match(lines[i]);
            if (!top.Success) continue;
            var bottom = SecondRow().Match(lines[i + 1]);
            if (!bottom.Success) continue;
            var source = lines[i] + "\n" + lines[i + 1];
            if (!Compact(source).Contains(selection, StringComparison.Ordinal)) continue;
            var a = top.Groups[1].Value;
            var b = bottom.Groups[1].Value;
            var c = top.Groups[2].Value;
            var d = bottom.Groups[2].Value;
            if (locate(a) is { } ra && locate(b) is { } rb && locate(c) is { } rc && locate(d) is { } rd)
                yield return new(new(a, ra), new(b, rb), new(c, rc), new(d, rd), source);
        }
    }

    internal static string? Resolve(string raw, IReadOnlyList<PdfPageLayout> pages, PdfDrag drag)
    {
        var (start, end) = drag.Start.Y < drag.End.Y ? (drag.Start, drag.End) : (drag.End, drag.Start);
        if (start.X >= end.X || start.Y == end.Y) return null;
        var selection = Compact(raw);
        var separator = raw.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        string? match = null;
        foreach (var page in pages)
        {
            foreach (var grid in page.InlineChoices.Concat(SeparateGrids(page.Blocks)))
            {
                if (!IsGrid(grid)) continue;
                var result = SelectedCells(grid, page.Bounds, start, end, selection, drag.Start.Y > drag.End.Y);
                if (result is null) continue;
                if (match is not null) return null; // 版面证据不唯一
                match = string.Join(separator, result.Select(cell => cell.Text.Trim()));
            }
        }
        return match;
    }

    // Edge 按列导出独立文本节点。只允许剔除同一选区内、能在原始节点顺序中逐字核实的夹带内容。
    private static IEnumerable<PdfOptionGrid> SeparateGrids(IReadOnlyList<PdfTextBlock> blocks)
    {
        var labels = blocks.Select(block => Label().Match(block.Text.Trim()).Groups[1].Value).ToArray();
        for (var i = 0; i < blocks.Count; i++)
        {
            if (labels[i] != "A") continue;
            var a = blocks[i];
            var b = -1;
            var c = -1;
            for (var j = i + 1; j < Math.Min(i + 16, blocks.Count); j++)
            {
                if (labels[j] == "B" && b == -1 && NextRow(a.Bounds, blocks[j].Bounds)) b = j;
                if (labels[j] == "C" && c == -1 && Aligned(a.Bounds, blocks[j].Bounds)) c = j;
                if (labels[j] != "D" || b < 0 || c < 0 || !Aligned(blocks[b].Bounds, blocks[j].Bounds)) continue;
                var first = FindNumber(blocks, i);
                if (!OnlyAdjacentOptions(blocks, labels, first, i, b, c, j)) break;
                if (first < i)
                {
                    var number = blocks[first];
                    a = new(number.Text.Trim() + " " + a.Text.Trim(), Rect.Union(number.Bounds, a.Bounds));
                }
                string Through(int last) =>
                    string.Join("\n", blocks.Skip(first).Take(last - first + 1).Select(block => block.Text));
                yield return new(a, blocks[b], blocks[c], blocks[j], Through(j), Through(b));
                break;
            }
        }
    }

    [GeneratedRegex(@"^[0-9]{1,4}[.、]$", RegexOptions.NonBacktracking)]
    private static partial Regex QuestionNumber();

    // 节点顺序吻合不代表夹在中间的内容都能删除。只接受上下题的同列选项和后续题号。
    private static bool OnlyAdjacentOptions(IReadOnlyList<PdfTextBlock> blocks, string[] labels,
        int first, int a, int b, int c, int d)
    {
        var top = blocks[a].Bounds;
        var bottom = blocks[b].Bounds;
        var number = blocks[first].Text.TrimStart().Split(['.', '、'], 2)[0];
        for (var i = first + 1; i < d; i++)
        {
            if (i == a || i == b || i == c) continue;
            var box = blocks[i].Bounds;
            if (box.Bottom > top.Top && box.Top < bottom.Bottom) return false;
            if (labels[i].Length > 0)
            {
                var column = labels[i] is "A" or "B" ? bottom : blocks[c].Bounds;
                if (Math.Abs(box.Left - column.Left) > top.Height) return false;
                continue;
            }
            var text = blocks[i].Text.Trim();
            if (!QuestionNumber().IsMatch(text) || box.Top < bottom.Bottom
                || Math.Abs(box.Left - blocks[first].Bounds.Left) > top.Height
                || !int.TryParse(number, out var n) || !int.TryParse(text[..^1], out var next)
                || next - n is < 1 or > 3) return false;
        }
        return true;
    }

    // 题号可能作为一列独立导出，紧邻 A 节点的上一个编号未必属于当前行。
    private static int FindNumber(IReadOnlyList<PdfTextBlock> blocks, int index)
    {
        if (!blocks[index].Text.TrimStart().StartsWith('A')) return index;
        var option = blocks[index].Bounds;
        for (var i = index - 1; i >= Math.Max(0, index - 4); i--)
        {
            var box = blocks[i].Bounds;
            if (Aligned(box, option) && option.Left - box.Right <= option.Height
                && QuestionNumber().IsMatch(blocks[i].Text.Trim())) return i;
        }
        return index;
    }

    private static bool Aligned(Rect left, Rect right) =>
        Math.Abs(left.Top - right.Top) <= left.Height * 0.4 && left.Right < right.Left;

    private static bool NextRow(Rect top, Rect bottom) =>
        bottom.Top >= top.Top + top.Height * 0.8 && bottom.Top <= top.Top + top.Height * 2.2;

    private static bool IsGrid(PdfOptionGrid grid)
    {
        var (a, b, c, d, _, _) = grid;
        var height = a.Bounds.Height;
        return height > 0 && Aligned(a.Bounds, c.Bounds) && Aligned(b.Bounds, d.Bounds)
            && NextRow(a.Bounds, b.Bounds) && NextRow(c.Bounds, d.Bounds)
            && Math.Abs(a.Bounds.Left - b.Bounds.Left) <= height * 3
            && Math.Abs(c.Bounds.Left - d.Bounds.Left) <= height
            && new[] { a, b, c, d }.All(cell => cell.Bounds.Width > height
                && cell.Bounds.Height >= height * 0.6 && cell.Bounds.Height <= height * 1.5);
    }

    private static PdfTextBlock[]? SelectedCells(PdfOptionGrid grid, Rect page, ScreenPoint start, ScreenPoint end,
        string selection, bool reverse)
    {
        var (a, b, c, d, source, left) = grid;
        var native = Compact(source);
        // 独立节点可能夹带下一题。只有完整原生序列（或反拖漏掉题号首位）才可重排。
        bool Covers(string text) => selection == text
            || (reverse && char.IsAsciiDigit(text[0]) && selection == text[1..]);
        if (Covers(native) && MatchesSpan(a.Bounds, d.Bounds, page, start, end)) return [a, b, c, d];
        if (left is not null && Covers(Compact(left)) && MatchesSpan(a.Bounds, b.Bounds, page, start, end))
            return [a, b];

        // 同一文本块的反拖可能整格漏选。核验原始行序、两端物理位置及至少一个完整选项。
        var rows = Compact(a.Text + c.Text + b.Text + d.Text);
        if (native != rows || !rows.Contains(selection, StringComparison.Ordinal)) return null;
        if (end.X >= d.Bounds.Right && rows[^1] is '.' or '。' && rows[..^1].EndsWith(selection, StringComparison.Ordinal))
            selection += rows[^1];
        if (selection == rows && AtEdges(a.Bounds, d.Bounds, start, end)) return [a, b, c, d];
        if (AtEdges(a.Bounds, b.Bounds, start, end) && OverlapsBoth(selection, a, b)) return [a, b];
        if (AtEdges(c.Bounds, d.Bounds, start, end) && OverlapsBoth(selection, c, d)) return [c, d];
        if (reverse && AtEdges(a.Bounds, d.Bounds, start, end) && rows.EndsWith(selection, StringComparison.Ordinal)
            && selection.Contains(Compact(c.Text + b.Text + d.Text), StringComparison.Ordinal)) return [a, b, c, d];
        return null;
    }

    private static bool OverlapsBoth(string selection, PdfTextBlock first, PdfTextBlock last)
    {
        var top = Compact(first.Text);
        var bottom = Compact(last.Text);
        return (selection.StartsWith(top, StringComparison.Ordinal)
                && selection.Contains(bottom[..Math.Min(6, bottom.Length)], StringComparison.Ordinal))
            || (selection.EndsWith(bottom, StringComparison.Ordinal)
                && selection.Contains(top[Math.Max(0, top.Length - 6)..], StringComparison.Ordinal));
    }

    private static bool AtEdges(Rect first, Rect last, ScreenPoint start, ScreenPoint end) =>
        start.Y >= first.Top && start.Y <= first.Bottom && end.Y >= last.Top && end.Y <= last.Bottom
        && start.X >= first.Left - first.Height && start.X <= first.Left + first.Height * 0.25
        && end.X >= last.Right - last.Height * 0.25 && end.X <= last.Right + last.Height;

    private static bool MatchesSpan(Rect first, Rect last, Rect page, ScreenPoint start, ScreenPoint end)
    {
        if (AtEdges(first, last, start, end)) return true;
        // 已落在实测行内但只选了半句，不能用缩放推算把起点平移到行首。
        if (start.Y >= first.Top && start.Y <= first.Bottom && end.Y >= last.Top && end.Y <= last.Bottom)
            return false;
        // 部分阅读器缩放后仍给出未缩放的节点坐标。仅在原生内容完整时允许校验相对跨度。
        var scale = (end.X - start.X) / (last.Right - first.Left);
        var center = page.Left + page.Width / 2;
        return scale is >= 0.5 and <= 3
            && Math.Abs(center + (first.Left - center) * scale - start.X) <= first.Height
            && Math.Abs((last.Top - first.Top) * scale - (end.Y - start.Y)) <= first.Height * scale * 0.6;
    }
}
