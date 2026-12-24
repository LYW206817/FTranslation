using System.Text.RegularExpressions;

namespace FastTranslation.Core.Speech;

/// <summary>标准模式电影字幕的显示规则。只读当前草稿，不参与断句、翻译或全文拼接。</summary>
public static partial class StandardCaptionReading
{
    // 切换口播时，逗号后被打断的虚词可能紧接下一句冠词。此时只预览逗号前的
    // 内容。若之前的部分已译，只留下新开头。下一帧重新判断，识别改词后自动恢复。
    [GeneratedRegex(@"(?:^|,)\s*(?:(?:and|or|but|of|in|on|at|for|to|with|from|a|an|the)\s+){0,2}(?:the|an|a)\s+(?:(?:or|and)\s+)?(?<next>(?:a|an|the)\s+\p{L})",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex InterruptedStart();

    public static string Preview(string draft)
    {
        var text = draft.Trim();
        if (text.Length == 0) return text;
        var interrupted = InterruptedStart().Match(text);
        if (interrupted.Success)
        {
            if (interrupted.Index > 0) text = text[..(interrupted.Index + 1)];
            else
            {
                // 没有逗号作依据时，至少要有两个残词，避免误删 The A team 中的冠词。
                int next = interrupted.Groups["next"].Index;
                if (text.AsSpan(0, next).TrimEnd().Contains(' ')) text = text[next..];
            }
        }

        // 只预览紧接着要读的一句，后续草稿仍完整留在原文内。英文称谓、缩写和小数不切。
        int words = 0;
        for (int i = 0; i < text.Length; i++)
        {
            if (char.IsAsciiLetter(text[i]) && (i == 0 || char.IsWhiteSpace(text[i - 1]))) words++;
            // 识别器也可能把换片处的尾词和新开头粘成一个词。只在已形成短语后
            // 收住逗号，金额分隔符和短列举不受影响。译文到达后由新切点继续预览。
            if (text[i] == ',' && words >= 3 && i + 1 < text.Length && char.IsWhiteSpace(text[i + 1]))
                return text[..(i + 1)];
            if (text[i] is not ('.' or '?' or '!')) continue;
            int end = StandardSpeechBoundary.AfterStop(text, i);
            if (end < text.Length && char.IsWhiteSpace(text[end])
                && StandardSpeechBoundary.EndsSentence(text.AsSpan(0, end)))
                return text[..end];
            i = end - 1;
        }
        return text;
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
