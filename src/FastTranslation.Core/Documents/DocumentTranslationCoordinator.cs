using System.Globalization;

namespace FastTranslation.Core.Documents;

/// <summary>一次文档翻译的结果。<see cref="FailedSegments"/> 大于 0 时译文里会有「【未翻译】」标记。</summary>
public sealed record DocumentJobResult(string OutputPath, int TotalSegments, int FailedSegments, long Chars)
{
    /// <summary>
    /// 没译成的段，按原文顺序（v72）。界面靠它列出「哪几段没译」并让用户重试；
    /// 只带段路径与原文，不回传译文，所以这份清单不会额外占多少内存。
    /// </summary>
    public IReadOnlyList<DocumentSegment> Failed { get; init; } = [];

    /// <summary>译稿已导出但未能持久化最新进度时，提醒用户下次可能重复计费。</summary>
    public string? Warning { get; init; }

    /// <summary>仅在当前结果仍可安全补译时启用重试。实际发送前会再次核对断点。</summary>
    public bool CanRetry => Retry is { IsActive: true };

    internal DocumentRetry? Retry { get; init; }
}

/// <summary>结果页可以连续补译。上一次补译已完成的段，即使磁盘断点被换回旧副本也不能再发。</summary>
internal sealed class DocumentRetry(string checkpoint, IReadOnlyList<DocumentSegment> failed)
{
    private readonly HashSet<int> _pending = failed.Select(segment => segment.Index).ToHashSet();

    internal bool IsActive { get; private set; } = true;

    internal bool Matches(DocumentJob job) => IsActive && checkpoint == job.CheckpointPath &&
        job.Segments.All(segment => !segment.NeedsTranslation || _pending.Contains(segment.Index));

    internal void Finish() => IsActive = false;

    internal void OnInterrupted(bool saved, IEnumerable<int> completed)
    {
        if (saved) _pending.ExceptWith(completed);
        else Finish();
    }
}

/// <summary>选中文件之后的预检结果：段数与预计要花的字符数（v72）。</summary>
public sealed record DocumentPreview(DocumentFormat Format, int TotalSegments, long Chars)
{
    /// <summary>解析时的文件大小，显示预检结果时无需再次打开用户文件。</summary>
    public long FileSize { get; init; }
}

/// <summary>
/// 文档翻译的编排：解析 → 断点回填 → 预检额度 → 逐段翻译 → 回写 → 清理断点。
/// <para>
/// 不碰 WPF，展示全靠三个回调（成功载荷 / 错误文案 / 进度），这样它既能被单测直接驱动，
/// 也能在界面之外（比如将来的命令行）复用。
/// </para>
/// </summary>
public sealed class DocumentTranslationCoordinator
{
    private const string SaveWarning = "未能保存最新断点，已暂停补译。重新开始可能重复消耗部分额度。";

    private readonly Func<DocumentFormat, IDocumentTranslator> _translatorFactory;
    private readonly Func<string, string, Guid, CancellationToken, Task<string>> _translateText;
    private readonly Func<string?> _outputDirectory;
    private readonly Action<DocumentJobResult> _present;
    private readonly Action<string> _reportError;
    private readonly Action<double, int, int> _progress;
    private readonly Action<string> _log;
    private readonly string? _checkpointDirectory;

    /// <param name="checkpointDirectory">
    /// 断点落点，null 用 <see cref="DocumentJob.DefaultDirectory"/>。做成可注入是为了测试不去碰用户的
    /// <c>%LOCALAPPDATA%</c>——测试往真实目录写断点会污染下一个跑测试的人。
    /// </param>
    /// <param name="log">意外异常的原始文本只进日志，不上屏；默认丢弃，界面会注入自己的诊断日志。</param>
    public DocumentTranslationCoordinator(
        Func<DocumentFormat, IDocumentTranslator> translatorFactory,
        Func<string, string, CancellationToken, Task<string>> translateText,
        Func<string?> outputDirectory,
        Action<DocumentJobResult> present,
        Action<string> reportError,
        Action<double, int, int> progress,
        string? checkpointDirectory = null,
        Action<string>? log = null)
        : this(translatorFactory, (text, language, _, token) => translateText(text, language, token),
            outputDirectory, present, reportError, progress, checkpointDirectory, log)
    {
        ArgumentNullException.ThrowIfNull(translateText);
    }

    /// <summary>把每个翻译单元的操作标识传给网关，使自动重试复用同一笔请求。</summary>
    public DocumentTranslationCoordinator(
        Func<DocumentFormat, IDocumentTranslator> translatorFactory,
        Func<string, string, Guid, CancellationToken, Task<string>> translateText,
        Func<string?> outputDirectory,
        Action<DocumentJobResult> present,
        Action<string> reportError,
        Action<double, int, int> progress,
        string? checkpointDirectory = null,
        Action<string>? log = null)
    {
        ArgumentNullException.ThrowIfNull(translatorFactory);
        ArgumentNullException.ThrowIfNull(translateText);
        ArgumentNullException.ThrowIfNull(outputDirectory);
        ArgumentNullException.ThrowIfNull(present);
        ArgumentNullException.ThrowIfNull(reportError);
        ArgumentNullException.ThrowIfNull(progress);

        _translatorFactory = translatorFactory;
        _translateText = translateText;
        _outputDirectory = outputDirectory;
        _present = present;
        _reportError = reportError;
        _progress = progress;
        _log = log ?? (_ => { });
        _checkpointDirectory = checkpointDirectory;
    }

    /// <summary>
    /// 翻译一份文档。<paramref name="remainingChars"/> 是这个账号还能用的字符额度，
    /// 传 null 表示不预检（例如用自带 Key 直连、额度不受我们限制）。
    /// </summary>
    public Task RunAsync(string sourcePath, string targetLanguage, int? remainingChars,
        CancellationToken cancellationToken) =>
        ExecuteAsync(sourcePath, targetLanguage, remainingChars, null, cancellationToken);

    /// <summary>
    /// 只补译上一份结果中失败的段，剩余额度按字符计算，null 表示不预检。
    /// 账号、文件版本、目标不匹配或已译段缺失时只报告错误，绝不自动退回整篇翻译。
    /// </summary>
    public Task RetryAsync(string sourcePath, string targetLanguage, int? remainingChars,
        DocumentJobResult previous, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(previous);
        return ExecuteAsync(sourcePath, targetLanguage, remainingChars, previous, cancellationToken);
    }

    private async Task ExecuteAsync(string sourcePath, string targetLanguage, int? remainingChars,
        DocumentJobResult? previous, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(sourcePath);
        ArgumentException.ThrowIfNullOrEmpty(targetLanguage);
        try
        {
            await RunCoreAsync(sourcePath, targetLanguage, remainingChars, previous, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // 用户主动取消：不是错误，界面上由调用方把状态还原。
        }
        catch (Exception ex)
        {
            _log($"document run failed: {ex.GetType().Name}: {ex.Message}");
            _reportError("文档翻译遇到意外错误，请重试。");
        }
    }

    /// <summary>
    /// 只解析不翻译：界面在用户选中文件后拿它显示「N 段 / 预计消耗 X 字符」，
    /// 与其后的 <see cref="RunAsync"/> 共用同一条解析与校验路径，两处口径不可能走偏。
    /// 校验不通过时返回 null 并已经报过错误文案。
    /// </summary>
    public async Task<DocumentPreview?> PreviewAsync(string sourcePath, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(sourcePath);
        try
        {
            var loaded = await LoadAsync(sourcePath, cancellationToken).ConfigureAwait(false);
            if (loaded is null) return null;

            var document = loaded.Value;
            return new DocumentPreview(document.Format, document.Segments.Count, document.Chars) { FileSize = document.FileSize };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception ex)
        {
            _log($"document preview failed: {ex.GetType().Name}: {ex.Message}");
            _reportError("读取文档失败，请检查文件后重试。");
            return null;
        }
    }

    private async Task RunCoreAsync(string sourcePath, string targetLanguage, int? remainingChars,
        DocumentJobResult? previous, CancellationToken cancellationToken)
    {
        var loaded = await LoadAsync(sourcePath, cancellationToken).ConfigureAwait(false);
        if (loaded is not { } document) return;

        var outputPath = BuildOutputPath(sourcePath, targetLanguage);
        var job = new DocumentJob(sourcePath, outputPath, targetLanguage, document.Segments,
            _checkpointDirectory, document.Revision);
        await job.TryRestoreCheckpointAsync(cancellationToken).ConfigureAwait(false);
        if (previous is not null && (previous.TotalSegments != job.TotalSegments || previous.Retry?.Matches(job) != true))
        {
            _reportError("文件、目标语言或断点与上次结果不符，本次重试未发送。请核对文件和语言。重新开始可能消耗已译段的额度。");
            return;
        }

        // v127：断点里已完成的段只计入进度，不再计入预检，否则续译时会因已付费的段被拒绝。
        var (pendingChars, translatable, alreadyDone) = MeasureSegments(job.Segments);
        if (remainingChars is { } remaining && pendingChars > remaining)
        {
            _reportError(string.Format(CultureInfo.InvariantCulture,
                "本月剩余额度只够 {0:N0} 字符，本次还需译 {1:N0} 字符", remaining, pendingChars));
            return;
        }

        _progress(0, alreadyDone, translatable);
        var progress = new InlineProgress(_progress, alreadyDone, translatable);
        var checkpoints = new DocumentCheckpoints(job, _log);
        IReadOnlyList<DocumentSegment> translated;
        string output;
        try
        {
            translated = await SegmentTranslator.TranslateWithOperationIdAsync(job.Segments,
                (text, id, token) => _translateText(text, job.TargetLanguage, id, token),
                progress, cancellationToken, checkpoints.RecordAsync).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            output = await ExportAsync(job, document.Translator, translated, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            // WhenAll 已等所有单元和回调退出。包括额度中断、用户取消、导出时失败在内都要补写最后一批。
            var saved = await checkpoints.FlushAsync().ConfigureAwait(false);
            previous?.Retry?.OnInterrupted(saved, checkpoints.CompletedIndices);
            ReportInterruption(error, saved, cancellationToken);
            return;
        }

        previous?.Retry?.Finish();
        await PresentResultAsync(job, checkpoints, translated, output, document.Chars).ConfigureAwait(false);
    }

    private async Task PresentResultAsync(DocumentJob job, DocumentCheckpoints checkpoints,
        IReadOnlyList<DocumentSegment> translated, string output, long chars)
    {
        var failed = translated.Where(segment => segment.Status == SegmentStatus.Failed).ToList();
        if (failed.Count == 0) job.DeleteCheckpoint();
        var complete = failed.Count == 0 || await checkpoints.FlushAsync().ConfigureAwait(false);
        _present(new DocumentJobResult(output, job.TotalSegments, failed.Count, chars)
        {
            Failed = failed,
            Retry = failed.Count > 0 && complete ? new DocumentRetry(job.CheckpointPath, failed) : null,
            Warning = complete ? null : SaveWarning,
        });
    }

    private static async Task<string> ExportAsync(DocumentJob job, IDocumentTranslator translator,
        IReadOnlyList<DocumentSegment> translated, CancellationToken cancellationToken)
    {
        // 网络翻译期间不锁原件。回写时重新核验，并持有不允许写入和替换的句柄直至文件提交。
        using var source = File.OpenRead(job.SourcePath);
        if (source.Length > DocumentLimits.MaxFileBytes ||
            await DocumentJob.ReadRevisionAsync(source, cancellationToken).ConfigureAwait(false) != job.Revision)
            throw new SourceChangedException();
        return await DocumentOutput.WriteUniqueAsync(job, translator, translated, cancellationToken).ConfigureAwait(false);
    }

    private void ReportInterruption(Exception error, bool saved, CancellationToken cancellationToken)
    {
        if (error is OperationCanceledException && cancellationToken.IsCancellationRequested)
        {
            if (!saved) _reportError(SaveWarning);
            return;
        }
        _log($"document interrupted: {error.GetType().Name}");
        var message = error switch
        {
            SourceChangedException or FileNotFoundException => "原文件已更改或移走，已停止导出。请重新选择文件。",
            QuotaExhaustedException quota => quota.Message + "。额度恢复后可重新开始。",
            _ => "文档翻译或导出失败，请检查文件后重试。",
        };
        _reportError(saved ? message : message + SaveWarning);
    }

    private sealed class SourceChangedException : IOException;

    /// <summary>
    /// 格式 → 大小 → 解析 → 内容上限，四道校验走完才把段交出去。
    /// 解析一次就把段与字符数一起带回来：只为显示预检再解析一遍，200 页 docx 要多花一秒。
    /// </summary>
    private async Task<LoadedDocument?> LoadAsync(string sourcePath, CancellationToken cancellationToken)
    {
        if (!DocumentFormats.TryFromPath(sourcePath, out var format))
        {
            _reportError($"不支持的格式，当前可以翻译 {DocumentFormats.SupportedExtensions}");
            return null;
        }

        using var source = File.OpenRead(sourcePath);
        var fileError = DocumentLimits.CheckFile(source.Length);
        if (fileError is not null)
        {
            _reportError(fileError);
            return null;
        }

        var translator = _translatorFactory(format);
        var segments = await translator.LoadAsync(sourcePath, cancellationToken).ConfigureAwait(false);
        var chars = MeasureSegments(segments).PendingChars;
        var contentError = DocumentLimits.CheckContent(segments.Count, chars)
            ?? DocumentLimits.CheckSegments(segments);
        if (contentError is not null)
        {
            _reportError(contentError);
            return null;
        }

        var revision = await DocumentJob.ReadRevisionAsync(source, cancellationToken).ConfigureAwait(false);
        return new LoadedDocument(format, translator, segments, chars, revision, source.Length);
    }

    /// <summary>断点回填前的预览数据，<see cref="Chars"/> 不包含跳过的段。</summary>
    private readonly record struct LoadedDocument(
        DocumentFormat Format,
        IDocumentTranslator Translator,
        IReadOnlyList<DocumentSegment> Segments,
        long Chars,
        string Revision,
        long FileSize);

    private static (long PendingChars, int Translatable, int AlreadyDone) MeasureSegments(
        IReadOnlyList<DocumentSegment> segments)
    {
        long pendingChars = 0;
        int translatable = 0, alreadyDone = 0;
        foreach (var segment in segments)
        {
            // 跳过段不会收到完成回调，计入分母就永远到不了 100%。
            if (segment.Status == SegmentStatus.Skipped) continue;
            translatable++;
            if (segment.NeedsTranslation) pendingChars += segment.Source.Length;
            else alreadyDone++;
        }
        return (pendingChars, translatable, alreadyDone);
    }

    /// <summary>
    /// 输出文件放用户选定的目录（默认源文件旁边），名字加语言后缀。
    /// 绝不覆盖源文件：翻译中途出错时用户至少还有原件，而「原件被半成品覆盖」是不可恢复的。
    /// </summary>
    private string BuildOutputPath(string sourcePath, string targetLanguage)
    {
        var directory = _outputDirectory() ?? Path.GetDirectoryName(sourcePath) ?? string.Empty;
        var name = Path.GetFileNameWithoutExtension(sourcePath);
        var extension = Path.GetExtension(sourcePath);
        return Path.Combine(directory, $"{name}.{targetLanguage}{extension}");
    }

    /// <summary>回调方负责切换到界面线程，避免 Progress 在每次报告时再投递一次。</summary>
    private sealed class InlineProgress(Action<double, int, int> report, int alreadyDone, int total) : IProgress<int>
    {
        public void Report(int value)
        {
            var done = alreadyDone + value;
            report(total == 0 ? 1 : Math.Clamp((double)done / total, 0, 1), done, total);
        }
    }
}
