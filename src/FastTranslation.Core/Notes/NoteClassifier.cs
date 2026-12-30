// 两端链接同一份纯规则，只切换命名空间，保留各自的公开类型和程序集边界。
#if FT_SERVER
namespace FastTranslation.Server.Domain;
#else
namespace FastTranslation.Core.Notes;
#endif

/// <summary>
/// 单词本的三个书架。同一张表按这个值过滤——已保存的条目可以从「单词」改归到「短语」，
/// 而不必删了重存（设计 §4.3）。
/// </summary>
public enum NoteKind
{
    Word = 0,
    Phrase = 1,
    Sentence = 2,
}

/// <summary>桌面输入校验和服务端持久化共用的笔记上限。</summary>
public static class NoteLimits
{
    /// <summary>备注去除首尾空白后最多包含的 UTF-16 代码单元数。</summary>
    public const int MaxAnnotationLength = 2000;
}

/// <summary>单词本分类的接口值，不依赖客户端展示文本。</summary>
public static partial class NoteKinds
{
    /// <summary>未知分类沿用语句本的协议值。</summary>
    public static string ToWire(NoteKind kind) => kind switch
    {
        NoteKind.Word => "word",
        NoteKind.Phrase => "phrase",
        _ => "sentence",
    };

    /// <summary>无效分类返回 false，并把输出设为语句。</summary>
    public static bool TryParse(string? wire, out NoteKind kind)
    {
        switch ((wire ?? string.Empty).Trim().ToLowerInvariant())
        {
            case "word": kind = NoteKind.Word; return true;
            case "phrase": kind = NoteKind.Phrase; return true;
            case "sentence": kind = NoteKind.Sentence; return true;
            default: kind = NoteKind.Sentence; return false;
        }
    }
}

/// <summary>客户端预选保存位置，服务端在请求未指定分类时采用同一规则。</summary>
public static class NoteClassifier
{
    public const int MaxWordLength = 24;
    public const int MaxPhraseWords = 6;
    public const int MaxPhraseLength = 80;

    // v63：中文常不带空格，不能把一整句当作单词。仅按基本汉字分档，保持已有词条的分类边界。
    public const int MaxCjkWordChars = 3;
    public const int MaxCjkPhraseChars = 8;

    /// <summary>按原文推断书架；空白、超长或有句末标点的内容归入语句。</summary>
    public static NoteKind Classify(string? source)
    {
        var text = source.AsSpan().Trim();
        if (text.IsEmpty || text.Length > MaxPhraseLength || text[^1] is '.' or '!' or '?' or '。' or '！' or '？' or '…')
            return NoteKind.Sentence;

        // 首尾已裁去空白；仅在从空白进入正文时计词，连续空白不产生空词，也不为拆词分配子串。
        var wordCount = 0;
        var cjkCount = 0;
        var wasWhiteSpace = true;
        var hasClauseSeparator = false;
        foreach (var c in text)
        {
            var isWhiteSpace = char.IsWhiteSpace(c);
            if (wasWhiteSpace && !isWhiteSpace) wordCount++;
            wasWhiteSpace = isWhiteSpace;

            if (c is >= '\u4E00' and <= '\u9FFF') cjkCount++;
            else if (c is '，' or ',' or '、' or '；' or ';' or '：' or ':') hasClauseSeparator = true;
        }

        // 分句符只影响含汉字的文本；中英混排即使汉字很少，有空白也不能当作单词。
        if (cjkCount > 0)
        {
            if (hasClauseSeparator || cjkCount > MaxCjkPhraseChars) return NoteKind.Sentence;
            return cjkCount <= MaxCjkWordChars && wordCount == 1 ? NoteKind.Word : NoteKind.Phrase;
        }

        if (wordCount == 1 && text.Length <= MaxWordLength) return NoteKind.Word;
        return wordCount <= MaxPhraseWords ? NoteKind.Phrase : NoteKind.Sentence;
    }
}
