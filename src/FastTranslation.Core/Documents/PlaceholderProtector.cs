using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace FastTranslation.Core.Documents;

/// <summary>
/// 把不该被翻译的东西（代码、URL、变量占位、HTML 标签）换成哨兵 <c>⟦n⟧</c>，译完再换回来。
/// <para>
/// 用 <c>⟦n⟧</c> 而不是 <c>[[n]]</c>：后者由 ASCII 字母数字与常见标点组成，模型很容易
/// 顺手把 <c>[[1]]</c> 改写成 <c>[1]</c> 或按目标语言习惯调整；U+27E6/U+27E7 不在任何
/// 自然语言的正文标点里，被原样保留的概率高得多。即便这样也没有官方保证，
/// 所以回填时必须数哨兵——少一个就整段作废，绝不让丢掉代码块的译文写回文档。
/// </para>
/// </summary>
internal static class PlaceholderProtector
{
    private const char SentinelOpen = '\u27E6';

    private const char SentinelClose = '\u27E7';

    private static readonly Regex PlaceholderPattern = new(
        // 顺序即优先级：围栏代码块里可以含有 URL 与行内 code，必须先整块吞掉。
        @"(?<fence>```[\s\S]*?```)"
        + @"|(?<code>`[^`\r\n]+`)"
        + @"|(?<url>https?://[^\s<>()\[\]]+)"
        + @"|(?<mail>[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,})"
        + @"|(?<var>\{\d+\}|%[sd])"
        + @"|(?<tag></?[A-Za-z][A-Za-z0-9-]*(?:\s[^<>]{0,79})?/?>)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex SentinelPattern = new(
        "\u27E6(\\d+)\u27E7",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>把源串里的受保护片段换成哨兵，<paramref name="originals"/> 按编号顺序给出原文。</summary>
    internal static string Protect(string source, out IReadOnlyList<string> originals)
    {
        var captured = new List<string>();
        var protectedText = PlaceholderPattern.Replace(source, match =>
        {
            captured.Add(match.Value);
            return SentinelOpen + captured.Count.ToString(CultureInfo.InvariantCulture) + SentinelClose;
        });
        originals = captured;
        return protectedText;
    }

    /// <summary>
    /// 按编号换回原文。任何一个编号缺失、重复或越界都返回 <paramref name="ok"/> = false，
    /// 调用方必须回退原文（宁可这段显示「未翻译」，也不要把缺了代码块的译文写进用户的文档）。
    /// </summary>
    internal static string Restore(string translated, IReadOnlyList<string> originals, out bool ok)
    {
        ArgumentNullException.ThrowIfNull(translated);
        ArgumentNullException.ThrowIfNull(originals);
        // 本来就没有受保护片段：译文原样收下。这里若返回 false，几乎所有普通段落都会
        // 被判定成「哨兵对不上」而整段作废——那会把占位符机制变成一份什么都译不出来的文档。
        if (originals.Count == 0)
        {
            ok = true;
            return translated;
        }

        ok = false;

        var seen = new HashSet<int>();
        var builder = new StringBuilder(translated.Length);
        var position = 0;
        foreach (Match match in SentinelPattern.Matches(translated))
        {
            // v143：模型偶尔写出位数失控的哨兵（或把编号写成超大数字）。int.Parse 抛
            // OverflowException 会整篇文档中止；按「哨兵对不上」整段放弃更符合这里的恢复语义。
            if (!int.TryParse(match.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number)
                || number < 1 || number > originals.Count || !seen.Add(number))
            {
                return translated;
            }
            builder.Append(translated, position, match.Index - position);
            builder.Append(originals[number - 1]);
            position = match.Index + match.Length;
        }

        // 编号集合必须与原文完全一致：模型可能漏掉一个，也可能凭空多写一个哨兵。
        if (seen.Count != originals.Count) return translated;
        builder.Append(translated, position, translated.Length - position);
        ok = true;
        return builder.ToString();
    }
}
