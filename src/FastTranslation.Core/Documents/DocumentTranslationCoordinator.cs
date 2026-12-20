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
}

/// <summary>选中文件之后的预检结果：段数与预计要花的字符数（v72）。</summary>
public sealed record DocumentPreview(DocumentFormat Format, int TotalSegments, long Chars);

/// <summary>
/// 文档翻译的编排：解析 → 断点回填 → 预检额度 → 逐段翻译 → 回写 → 清理断点。
/// <para>
/// 不碰 WPF，展示全靠三个回调（成功载荷 / 错误文案 / 进度），这样它既能被单测直接驱动，
/// 也能在界面之外（比如将来的命令行）复用。
/// </para>
/// </summary>
public sealed class DocumentTranslationCoordinator
{
    private const int PartialSaveIntervalMs = 10_000;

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
    public async Task RunAsync(
        string sourcePath,
        string targetLanguage,
        int? remainingChars,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(sourcePath);
        ArgumentException.ThrowIfNullOrEmpty(targetLanguage);
        try
        {
            await RunCoreAsync(sourcePath, targetLanguage, remainingChars, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // 用户主动取消：不是错误，界面上由调用方把状态还原。
        }
        catch (QuotaExhaustedException ex)
        {
            // 额度耗尽会让整份作业停下来，所以文案要说清「已经译好的部分还在」，
            // 否则用户会以为白等了——断点已经写盘，换 Key 或续费后重开就接着译。
            _reportError(ex.Message + "。已译好的段落已保存在断点里，额度恢复后再对同一份文件点开始会接着译。");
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

            var (format, _, segments, chars) = loaded.Value;
            return new DocumentPreview(format, segments.Count, chars);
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

    private async Task RunCoreAsync(
        string sourcePath,
        string targetLanguage,
        int? remainingChars,
        CancellationToken cancellationToken)
    {
        var loaded = await LoadAsync(sourcePath, cancellationToken).ConfigureAwait(false);
        if (loaded is not { } document) return;

        var outputPath = BuildOutputPath(sourcePath, targetLanguage);
        var job = new DocumentJob(sourcePath, outputPath, targetLanguage, document.Segments, _checkpointDirectory);
        await job.TryRestoreCheckpointAsync(cancellationToken).ConfigureAwait(false);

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
        var translated = await TranslateSegmentsAsync(job, progress, cancellationToken).ConfigureAwait(false);
        await ExportAsync(job, document, translated, cancellationToken).ConfigureAwait(false);
    }

    private Task<IReadOnlyList<DocumentSegment>> TranslateSegmentsAsync(
        DocumentJob job, IProgress<int> progress, CancellationToken cancellationToken)
    {
        var partial = new Dictionary<int, DocumentSegment>();
        var gate = new object();
        var saving = false;
        long lastSavedAt = 0;

        // 合段、并发与重试由 SegmentTranslator 统一调度；原样传递操作标识，重试才能复用同一笔请求。
        return SegmentTranslator.TranslateWithOperationIdAsync(job.Segments,
            (text, operationId, token) => _translateText(text, job.TargetLanguage, operationId, token),
            progress, cancellationToken, SavePartialAsync);

        async Task SavePartialAsync(IReadOnlyList<DocumentSegment> done)
        {
            // 并发单元只在锁内登记结果和选出唯一写入者。按原文顺序取快照，锁外写盘，慢磁盘不挡其他单元。
            lock (gate)
            {
                foreach (var segment in done) partial[segment.Index] = segment;
                if (saving || Environment.TickCount64 - lastSavedAt < PartialSaveIntervalMs) return;
                saving = true;
            }

            try
            {
                DocumentSegment[] snapshot;
                lock (gate)
                {
                    snapshot = [.. job.Segments.Select(segment => partial.GetValueOrDefault(segment.Index, segment))];
                }
                // 用户取消或额度耗尽时仍要保存成功段；整份断点写盘开销高，只在写成后开始下一轮节流。
                await WithSegments(job, snapshot).SaveCheckpointAsync(CancellationToken.None).ConfigureAwait(false);
                lock (gate) lastSavedAt = Environment.TickCount64;
            }
            catch (Exception)
            {
                // 断点写盘失败只影响续译能力，不能把正在进行的翻译打断。
            }
            finally
            {
                lock (gate) saving = false;
            }
        }
    }

    private async Task ExportAsync(DocumentJob job, LoadedDocument document,
        IReadOnlyList<DocumentSegment> translated, CancellationToken cancellationToken)
    {
        var finished = WithSegments(job, translated);
        await document.Translator.WriteBackAsync(job.SourcePath, job.OutputPath, translated, cancellationToken)
            .ConfigureAwait(false);

        // 回写成功后才可删除断点；有失败段时保留成功段，重试就不会重复消耗额度。
        var failed = translated.Where(segment => segment.Status == SegmentStatus.Failed).ToList();
        if (failed.Count == 0) finished.DeleteCheckpoint();
        else await finished.SaveCheckpointAsync(CancellationToken.None).ConfigureAwait(false);

        _present(new DocumentJobResult(job.OutputPath, job.TotalSegments, failed.Count, document.Chars) { Failed = failed });
    }

    private DocumentJob WithSegments(DocumentJob job, IReadOnlyList<DocumentSegment> segments) =>
        new(job.SourcePath, job.OutputPath, job.TargetLanguage, segments, _checkpointDirectory);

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

        var fileError = DocumentLimits.CheckFile(new FileInfo(sourcePath).Length);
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

        return new LoadedDocument(format, translator, segments, chars);
    }

    /// <summary>断点回填前的预览数据，<see cref="Chars"/> 不包含跳过的段。</summary>
    private readonly record struct LoadedDocument(
        DocumentFormat Format,
        IDocumentTranslator Translator,
        IReadOnlyList<DocumentSegment> Segments,
        long Chars);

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
