namespace FastTranslation.Core.Documents;

/// <summary>按文档原位置合并短段；只有整包译文能逐段对齐时才能写回。</summary>
internal static class SegmentBatches
{
    // v75：短段逐条提交会耗尽请求配额；仍需给分隔符和占位符膨胀留出余量。
    // 合并边界见 .agents/design/2026-10-31-语音与文档翻译-设计文档.md §5.3。
    private const int MergeMaxSegments = 20;
    private const int MergeMaxSegmentChars = 2_000;
    private const int MergeMaxTotalChars = 4_000;
    private const string Separator = "\n\n";

    internal static IReadOnlyList<IReadOnlyList<DocumentSegment>> Build(IReadOnlyList<DocumentSegment> segments)
    {
        var units = new List<IReadOnlyList<DocumentSegment>>();
        List<DocumentSegment>? current = null;
        var chars = 0;
        foreach (var segment in segments)
        {
            if (!segment.NeedsTranslation) continue;
            if (current is null || !CanMerge(current, chars, segment))
            {
                current = [];
                units.Add(current);
                chars = 0;
            }

            current.Add(segment);
            // 合并上限按原文累计；节流则按保护后实际送译的长度计算。
            chars += segment.Source.Length;
        }

        return units;
    }

    internal static string Protect(IReadOnlyList<DocumentSegment> unit, out IReadOnlyList<string>[] originals)
    {
        // 每段的哨兵都从 1 起，不能先拼包再保护，否则相邻段的编号会串。
        originals = new IReadOnlyList<string>[unit.Count];
        if (unit.Count == 1) return PlaceholderProtector.Protect(unit[0].Source, out originals[0]);

        var texts = new string[unit.Count];
        for (var i = 0; i < unit.Count; i++)
            texts[i] = PlaceholderProtector.Protect(unit[i].Source, out originals[i]);
        return string.Join(Separator, texts);
    }

    internal static IReadOnlyList<DocumentSegment>? TryRestore(
        IReadOnlyList<DocumentSegment> unit, string translated, IReadOnlyList<string>[] originals)
    {
        // 单段中的空行属于正文，只有合并请求才以空行回切。
        if (unit.Count == 1)
            return Restore(unit[0], translated, originals[0]) is { } single ? [single] : null;

        var pieces = translated.Split(Separator);
        if (pieces.Length != unit.Count) return null;

        var filled = new List<DocumentSegment>(unit.Count);
        for (var i = 0; i < unit.Count; i++)
        {
            // 哪怕只有一段的哨兵不匹配，也不能断定其它片段仍对应原位置。
            var segment = Restore(unit[i], pieces[i], originals[i]);
            if (segment is null) return null;
            filled.Add(segment);
        }

        return filled;
    }

    private static DocumentSegment? Restore(DocumentSegment segment, string translated, IReadOnlyList<string> originals)
    {
        var target = PlaceholderProtector.Restore(translated, originals, out var ok);
        return ok ? segment with { Target = target, Status = SegmentStatus.Done } : null;
    }

    private static bool CanMerge(List<DocumentSegment> current, int chars, DocumentSegment next)
    {
        var last = current[^1];
        if (current.Count >= MergeMaxSegments) return false;
        if (!PartOf(last.Path).Equals(PartOf(next.Path), StringComparison.Ordinal)) return false;
        // 已完成或跳过的段会留下序号空洞；跨过它合包可能让回写错位。
        if (next.Index != last.Index + 1) return false;
        if (last.Source.Length >= MergeMaxSegmentChars || next.Source.Length >= MergeMaxSegmentChars) return false;
        return chars + next.Source.Length <= MergeMaxTotalChars;
    }

    private static ReadOnlySpan<char> PartOf(string path)
    {
        var hash = path.LastIndexOf('#');
        return hash < 0 ? ReadOnlySpan<char>.Empty : path.AsSpan(0, hash);
    }
}
