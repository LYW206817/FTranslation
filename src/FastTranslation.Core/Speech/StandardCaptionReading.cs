using System.Text.RegularExpressions;

namespace FastTranslation.Core.Speech;

/// <summary>标准模式电影字幕的显示规则。只读当前草稿，不参与断句、翻译或全文拼接。</summary>
public static partial class StandardCaptionReading
{
    [GeneratedRegex(@"\A,\s+(?:the|an|a)\s+[a-z]\s+(?:or|and)\z", RegexOptions.CultureInvariant)]
    private static partial Regex InterruptedTail();

    /// <summary>
    /// 标准模式预览升行时按已确认的分段排除逗号后的残词，合读时保留前一片。
    /// cut 为清空后首个可见片段的 UTF-16 起点。其他模式或无法对齐时原样返回电影字幕原文。
    /// 不改动全文、合读范围和清空位置。
    /// </summary>
    public static string PairedSource(SpeechTranscriptLine line, CaptionStart cut, CaptionText movie)
    {
        var text = movie.Secondary;
        if (!line.IsStandard || text.Length == 0 || movie.Primary.Length == 0 || cut.Source < 0) return text;
        var end = line.Cue.Target == line.Target.Length ? line.Cue.Source : line.Source.Length;
        var start = end - text.Length;
        if (start < cut.Source || end > line.Source.Length || !line.Source.AsSpan(start, text.Length).SequenceEqual(text))
            return text;
        for (int i = line.Boundaries.Length - 1; i >= 0; i--)
        {
            int at = line.Boundaries[i].Source;
            if (at < start || at <= cut.Source) break;
            if (at >= end || !line.Source.AsSpan(cut.Source, at - cut.Source).TrimEnd().EndsWith(",")) continue;
            var tail = text[(at - start)..];
            int next = StandardSpeechBoundary.InterruptedOpening(tail);
            if (next == 0) continue;
            if (at == start) return tail[next..];
            return string.Concat(text.AsSpan(0, at - start).TrimEnd(), " ", tail.AsSpan(next));
        }
        return text;
    }

    public static string Preview(string draft) => Preview(draft, "");

    public static string Preview(string draft, string previous) => Preview(draft, previous, false);

    /// <summary>仅裁剪标准字幕下行。followsComma 表示本次可见草稿紧接已译的英文逗号。</summary>
    public static string Preview(string draft, string previous, bool followsComma)
    {
        var text = draft.Trim();
        // 正常逗号后的增字立即显示。只在明确句末换到新句，避免混读两段口播。
        int start = 0;
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] is not ('.' or '?' or '!')) continue;
            int end = StandardSpeechBoundary.AfterStop(text, i);
            if (end < text.Length && char.IsWhiteSpace(text[end])
                && StandardSpeechBoundary.EndsSentence(text.AsSpan(start, end - start)))
                start = end;
            i = end - 1;
        }

        if (start > 0)
        {
            var latest = text[start..].TrimStart();
            if (latest.Any(char.IsLetterOrDigit)) text = latest;
        }
        // 逗号可能随上一片升到上行。该上下文不能穿过新句或清空边界。
        int comma = text.LastIndexOf(',');
        if (comma > 0 || comma < 0 && followsComma && start == 0)
        {
            var tail = text.AsSpan(comma + 1).TrimStart();
            // 整块突现的残词只在未完成时收起。保留可能是变量的 a 和已显示的连续增字。
            bool added = previous.Length <= comma + 1 || !text.StartsWith(previous, StringComparison.Ordinal);
            bool interrupted = (tail.StartsWith("the") || tail.StartsWith("an"))
                && StandardSpeechBoundary.IsInterruptedPrefix(tail);
            if (added && (interrupted || comma > 0 && InterruptedTail().IsMatch(text.AsSpan(comma))))
                text = text[..(comma + 1)];
        }
        int next = StandardSpeechBoundary.InterruptedOpening(text, preview: true);
        return next == 0 ? text : text[next..];
    }

    public static bool IsConnector(string source)
    {
        var word = source.AsSpan().Trim();
        if (word.EndsWith(".")) word = word[..^1];
        return word.Equals("because", StringComparison.OrdinalIgnoreCase)
            || word.Equals("although", StringComparison.OrdinalIgnoreCase)
            || word.Equals("unless", StringComparison.OrdinalIgnoreCase)
            || word.Equals("whereas", StringComparison.OrdinalIgnoreCase)
            || word.Equals("and", StringComparison.OrdinalIgnoreCase)
            || word.Equals("but", StringComparison.OrdinalIgnoreCase);
    }
}
