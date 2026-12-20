namespace FastTranslation.Platform.Windows;

/// <summary>译图窗用于显示和保存的 OCR 译文、语种与模型。</summary>
public sealed record ImageNoteContext(string TargetText, string SourceLang, string TargetLang, string Model)
{
    public static readonly ImageNoteContext Empty = new(string.Empty, string.Empty, string.Empty, string.Empty);
}

/// <summary>点「保存到单词本」时带出的载荷：原文取识别框里当前的内容，译文只在原文没被改过时才带。</summary>
public sealed record ImageNoteDraft(string SourceText, string TargetText, string SourceLang, string TargetLang, string Model)
{
    /// <summary>
    /// 用户改了识别文本后语义可能分叉，此时宁可留空也不要存一句对不上的译文；
    /// 模型名跟着译文一起丢，否则单词本会显示「这句是 qwen-mt-flash 翻的」而其实没有。
    /// </summary>
    public static ImageNoteDraft Create(string? originalText, string? editedText, ImageNoteContext? context)
    {
        var source = editedText?.Trim() ?? string.Empty;
        var note = context ?? ImageNoteContext.Empty;
        var target = note.TargetText.Trim();
        var keepTranslation = target.Length > 0
            && string.Equals(source, originalText?.Trim(), StringComparison.Ordinal);
        return new ImageNoteDraft(
            source,
            keepTranslation ? target : string.Empty,
            note.SourceLang,
            note.TargetLang,
            keepTranslation ? note.Model : string.Empty);
    }
}
