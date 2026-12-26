namespace FastTranslation.Core;

/// <summary>注入到协调器里的平台取词接口（Core 保持不依赖 Win32）。</summary>
public interface ISelectionCapture
{
    event Action<TriggerEvent>? TriggerRaised;

    /// <summary>读取触发窗口的选区。读不到文字时保留原窗口和已识别的编辑区。</summary>
    Task<CapturedSelection> ReadSelectionAsync(TriggerEvent trigger, CancellationToken cancellationToken);

    /// <summary>仅在来源可核验时向原窗口发 Ctrl+C，返回文本前再次核对焦点与选区。</summary>
    Task<CapturedSelection> ReadViaClipboardAsync(CapturedSelection source, CancellationToken cancellationToken);
}

public interface IResultPresenter
{
    void ShowLoading(string previewText, CapturedSelection source);
    void ShowCard(TranslationResult result, CapturedSelection source);
    void ShowTransientError(string message);
    void HideCard();
}

public enum WriteBackOutcome
{
    NotApplicable,
    Replaced,
    Inserted,
    CopiedInstead,
    AbortedValidation,
    AbortedForeground,
    Failed,
}

public interface IWriteBack
{
    Task<WriteBackOutcome> ReplaceAsync(CapturedSelection source, string replacement, CancellationToken cancellationToken);

    /// <summary>把选区折叠到末尾，然后在原文之后输入译文。</summary>
    Task<WriteBackOutcome> InsertAsync(CapturedSelection source, string text, CancellationToken cancellationToken);
}
