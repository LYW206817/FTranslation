using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Text;
using FastTranslation.Core;
using static FastTranslation.Platform.Windows.PdfSelectionText;

namespace FastTranslation.Platform.Windows;

/// <summary>Edge 反向拖选的行首证据。只允许从对应的版面补回一个字，绝不按题号顺序猜。</summary>
internal static class PdfReverseSelection
{
    internal static string? FirstLine(string raw, PdfDrag? drag)
    {
        if (drag is not { } d || (d.Start.X <= d.End.X && d.Start.Y <= d.End.Y)) return null;
        var line = raw.AsSpan();
        var end = line.IndexOfAny('\r', '\n');
        if (end >= 0) line = line[..end];
        line = line.TrimEnd();
        if (line.IsEmpty || line.Length > 512) return null;
        if (end < 0) return line.Length >= 4 && IsHan(line[0]) && d.Start.X > d.End.X ? line.ToString() : null;
        if (d.Start.Y <= d.End.Y) return null;
        return line[0] == '.' || (line.Length >= 16 && char.IsAsciiLetterLower(line[0])) ? line.ToString() : null;
    }

    internal static PdfLineStart? Locate(AutomationElement element, string text, Rect box, string line, double top)
    {
        var index = text.IndexOf(line, StringComparison.Ordinal);
        if (index < 1 || index != text.LastIndexOf(line, StringComparison.Ordinal)) return null;
        var initial = text[index - 1];
        var full = initial + line;
        if (line == ".")
            return char.IsAsciiDigit(initial) && text.Trim() == full ? new(full, box, top) : null;

        var tail = char.IsAsciiLetterLower(line[0]);
        if (tail && (!char.IsAsciiLetterUpper(initial) || !text.TrimEnd().EndsWith(full, StringComparison.Ordinal)
            || index < 2 || char.IsAsciiLetterOrDigit(text[index - 2]))) return null;
        if (!tail && !IsHan(initial) && !(initial == 'A' && line[0] == '.')) return null;
        if (!element.TryGetCurrentPattern(TextPattern.Pattern, out var pattern) || pattern is not TextPattern tp)
            return null;
        var range = tp.DocumentRange.FindText(full, backward: false, ignoreCase: false);
        if (range is null) return null;
        if (tail)
        {
            // 后部页码在非 100% 缩放下可能没有可见行框。完整段尾还必须从独立的格式段开始。
            range.ExpandToEnclosingUnit(TextUnit.Format);
            return range.GetText(full.Length) == full ? new(full, box, top, IsBlockTail: true) : null;
        }

        // Edge 的行末偶尔多出下一行 1 像素宽的光标。标题须覆盖一整个实际文字段。
        var rects = range.GetBoundingRectangles().Where(r => r.Width > 1 && r.Height > 1).ToArray();
        if (rects is not [var row] || !tp.DocumentRange.GetBoundingRectangles().Any(r =>
            Math.Abs(r.Left - row.Left) <= 1 && Math.Abs(r.Right - row.Right) <= 1 && Math.Abs(r.Top - row.Top) <= 1))
            return null;
        return new(full, row, top);
    }

    internal static void Restore(string?[] lines, IReadOnlyList<PdfPageLayout> pages, PdfDrag drag, PdfPageLayout? beforeBreak)
    {
        if (lines[0] is not { } first) return;
        var clipped = first.TrimEnd();
        char? recovered = null;
        foreach (var page in pages)
        {
            for (var i = 0; i < page.Blocks.Count; i++)
            {
                if (page.Blocks[i].SelectedStart is not { } row || row.Text[1..] != clipped
                    || !CoversStart(drag, row, page.Bounds)) continue;
                if (!MatchesSelection(lines, page, i, row, beforeBreak)) continue;
                if (recovered.HasValue) return;
                recovered = row.Text[0];
            }
        }
        if (recovered is { } initial) lines[0] = initial + first;
    }

    private static bool MatchesSelection(string?[] lines, PdfPageLayout page, int index, PdfLineStart row,
        PdfPageLayout? beforeBreak)
    {
        var block = page.Blocks[index];
        if (row.IsBlockTail) return page == beforeBreak && block.Text.TrimEnd().EndsWith(row.Text, StringComparison.Ordinal);
        if (IsHan(row.Text[0])) return lines.Length == 1;
        if (row.Text[0] == 'A' && lines.Length >= 4)
        {
            var choices = row.Text + string.Concat(lines[1..4]);
            return lines[1]?.StartsWith("B.", StringComparison.Ordinal) == true
                && lines[2]?.StartsWith("C.", StringComparison.Ordinal) == true
                && lines[3]?.StartsWith("D.", StringComparison.Ordinal) == true
                && Compact(block.Text) == Compact(choices);
        }
        if (index + 1 >= page.Blocks.Count || row.Text.Length != 2 || !char.IsAsciiDigit(row.Text[0])) return false;
        var next = page.Blocks[index + 1];
        var body = Compact(string.Concat(lines.Skip(1)));
        return next.Bounds.Left >= block.Bounds.Left && Math.Abs(next.Bounds.Top - block.Bounds.Top) <= block.Bounds.Height / 2
            && body.Length >= 8 && body.Any(char.IsLetter) && Compact(next.Text) == body;
    }

    // Edge 的文本框仍按原始比例报告，纵向从文档顶端缩放，横向以页中心缩放。
    // 用纵向落点估算倍率，再独立检查横向边界；已落在字内的部分选区不得扩写。
    private static bool CoversStart(PdfDrag drag, PdfLineStart row, Rect page)
    {
        var bounds = row.Bounds;
        var center = page.Left + page.Width / 2;
        var y = bounds.Bottom - bounds.Height * (row.IsBlockTail ? 0.25 : 0.5);
        var distance = y - row.DocumentTop;
        var scale = Math.Abs(drag.End.Y - y) <= bounds.Height * 0.4 ? 1 :
            distance > 4 * bounds.Height ? (drag.End.Y - row.DocumentTop) / distance : 0;
        if (scale is < 0.5 or > 3) return false;
        double Project(double x) => center + (x - center) * scale;
        var dx = drag.End.X - Project(bounds.Left);
        var height = bounds.Height * scale;
        if (row.IsBlockTail)
            return drag.Start.Y > drag.End.Y && dx >= -height / 2 && dx <= bounds.Width * scale * 0.11;
        if (dx < -height || dx > height * 0.2) return false;
        if (!IsHan(row.Text[0])) return drag.Start.Y > drag.End.Y;
        return drag.Start.X > drag.End.X && Math.Abs(drag.Start.Y - drag.End.Y) <= height / 2
            && Math.Abs(drag.Start.X - Project(bounds.Right)) <= height * 0.35;
    }
}
