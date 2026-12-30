namespace FastTranslation.Core.Documents;

/// <summary>
/// 按翻译单元调度文档请求，处理并发、重试和降级，并按原文顺序返回结果。
/// <para>
/// 不做整份文档一次请求：qwen-mt 没有批量接口也没有「按编号对齐」的承诺，
/// 一份 200 页文档塞进一个请求既会超 <c>MaxInputLength</c>，也没有任何机制保证
/// 返回的是同样段数——那样一旦对不齐就没有可用的降级粒度。
/// </para>
/// </summary>
public static class SegmentTranslator
{
    /// <summary>同时在飞的请求数。取 4 是因为上游 RPM 60 与网关 RPM 40，再多只会在限流上排队。</summary>
    private const int MaxConcurrency = 4;

    /// <summary>单段/单单元的重试次数（含首次共 3 次）。</summary>
    private const int MaxAttempts = 3;

    /// <summary>
    /// 每分钟发出的请求数上限。取 30 是两侧限流的公共安全区：qwen-mt-flash 上游 60 RPM、
    /// 自建网关 40 RPM 且按用户 id 分桶，压到 30 才留得出重试的余量。
    /// </summary>
    private const int DefaultRequestsPerMinute = 30;

    /// <summary>
    /// v75：每分钟送上去的字符数上限，24,000。
    /// <para>
    /// 只按请求数节流挡不住限流——这是 v75 实测出来的。同样 30 RPM，一段 4,000 字符的请求
    /// 等于 120,000 字符/分钟，而 qwen-mt-flash 的配额是每分钟 35,000 token（中文约 1 字符
    /// 1 token）。实测：4,000 字符每 4 秒一次连发 12 次只有 3 次成功，改成每 6 秒一次则 10 次
    /// 全成；200 字符每 1 秒一次 20 次也全成。可见约束是字符量而不是请求次数。
    /// 留 30% 余量取 24,000，剩下的留给重试与同账号的划词翻译。
    /// </para>
    /// </summary>
    private const int DefaultCharsPerMinute = 24_000;

    /// <summary>
    /// 真实限速值，只在测试里调高。放开它是因为按 30 RPM 算一个请求要等 2 秒，
    /// 而单测里一个 5 次请求的用例就会实等 8 秒——测试要验的是「有没有按速率放行」，
    /// 不是「等够没有」。生产路径一律走 <see cref="DefaultRequestsPerMinute"/>。
    /// </summary>
    internal static int RequestsPerMinute { get; set; } = DefaultRequestsPerMinute;

    /// <summary>
    /// 一次失败之后让路多久（指数退避的基数）。测试里置零，否则重试用例要真等上几秒。
    /// </summary>
    internal static TimeSpan RetryBackoff { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>字符量限速，与 <see cref="RequestsPerMinute"/> 同理只在测试里调高。</summary>
    internal static int CharsPerMinute { get; set; } = DefaultCharsPerMinute;

    /// <summary>
    /// 翻译全部待译段，返回新的段列表（已译的段带 <see cref="SegmentStatus.Done"/> 与译文）。
    /// 单段失败不会抛异常，只会被标成 <see cref="SegmentStatus.Failed"/>，
    /// 让整份文档能落地并在界面上列出「哪几段没译成」——把 5000 段里的一段失败升级成整份失败，
    /// 等于几乎每份大文档都失败。
    /// </summary>
    public static Task<IReadOnlyList<DocumentSegment>> TranslateAsync(
        IReadOnlyList<DocumentSegment> segments,
        Func<string, CancellationToken, Task<string>> translate,
        IProgress<int>? progress,
        CancellationToken cancellationToken,
        Func<IReadOnlyList<DocumentSegment>, Task>? onUnitCompleted = null)
    {
        ArgumentNullException.ThrowIfNull(translate);
        return TranslateWithOperationIdAsync(segments, (text, _, token) => translate(text, token),
            progress, cancellationToken, onUnitCompleted);
    }

    internal static async Task<IReadOnlyList<DocumentSegment>> TranslateWithOperationIdAsync(
        IReadOnlyList<DocumentSegment> segments,
        Func<string, Guid, CancellationToken, Task<string>> translate,
        IProgress<int>? progress,
        CancellationToken cancellationToken,
        Func<IReadOnlyList<DocumentSegment>, Task>? onUnitCompleted = null)
    {
        ArgumentNullException.ThrowIfNull(segments);
        ArgumentNullException.ThrowIfNull(translate);

        var units = SegmentBatches.Build(segments);
        if (units.Count == 0) return segments;

        var run = new BatchRun(translate, progress, onUnitCompleted);
        using var gate = new SemaphoreSlim(MaxConcurrency, MaxConcurrency);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var tasks = new Task<IReadOnlyList<DocumentSegment>>[units.Count];
        for (var i = 0; i < units.Count; i++)
            tasks[i] = run.RunUnitAsync(units[i], gate, stop);

        IReadOnlyList<DocumentSegment>[] batches;
        try
        {
            batches = await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        catch (Exception) when (run.QuotaFailure is { } failure)
        {
            // 其它请求会因为联动取消而失败，不能用取消异常覆盖真正的额度错误。
            throw failure;
        }
        return MergeInSourceOrder(segments, batches);
    }

    private static IReadOnlyList<DocumentSegment> MergeInSourceOrder(
        IReadOnlyList<DocumentSegment> segments, IReadOnlyList<DocumentSegment>[] batches)
    {
        // 已译段和跳过段不在这轮批次里，按原始索引回填，不能用完成顺序代替文档顺序。
        var translated = new Dictionary<int, DocumentSegment>();
        foreach (var batch in batches)
        {
            foreach (var segment in batch)
                translated.Add(segment.Index, segment);
        }
        return [.. segments.Select(segment => translated.GetValueOrDefault(segment.Index, segment))];
    }

    // 进度、节流和首个额度错误只属于一份文档。并发门与取消源由外层持有，等所有单元退出后再释放。
    private sealed class BatchRun(
        Func<string, Guid, CancellationToken, Task<string>> translate,
        IProgress<int>? progress,
        Func<IReadOnlyList<DocumentSegment>, Task>? onUnitCompleted)
    {
        private readonly RequestPacer _pacer = new(RequestsPerMinute, CharsPerMinute, RetryBackoff);
        private QuotaExhaustedException? _quotaFailure;
        private int _completed;

        internal QuotaExhaustedException? QuotaFailure => _quotaFailure;

        internal async Task<IReadOnlyList<DocumentSegment>> RunUnitAsync(
            IReadOnlyList<DocumentSegment> unit, SemaphoreSlim gate, CancellationTokenSource stop)
        {
            await gate.WaitAsync(stop.Token).ConfigureAwait(false);
            IReadOnlyList<DocumentSegment> done;
            try
            {
                done = await TranslateUnitAsync(unit, translate, _pacer, onUnitCompleted, stop.Token).ConfigureAwait(false);
            }
            catch (QuotaExhaustedException ex)
            {
                // v75：额度耗尽影响整份文档，先记首个原因，再停止执行中和排队中的请求。
                Interlocked.CompareExchange(ref _quotaFailure, ex, null);
                await stop.CancelAsync().ConfigureAwait(false);
                throw;
            }
            finally
            {
                // 断点写盘不占翻译名额，也不能让回调异常触发重复送译。
                gate.Release();
            }

            // 二分降级的子包不单独上报：进度按原包完成段数累计，断点也仅保存一次。
            progress?.Report(Interlocked.Add(ref _completed, done.Count));
            if (onUnitCompleted is not null) await onUnitCompleted(done).ConfigureAwait(false);
            return done;
        }
    }

    private static async Task<IReadOnlyList<DocumentSegment>> TranslateUnitAsync(
        IReadOnlyList<DocumentSegment> unit,
        Func<string, Guid, CancellationToken, Task<string>> translate,
        RequestPacer pacer,
        Func<IReadOnlyList<DocumentSegment>, Task>? onInterrupted,
        CancellationToken cancellationToken)
    {
        var done = await TryTranslateUnitAsync(unit, translate, pacer, cancellationToken).ConfigureAwait(false);
        if (done is not null) return done;
        if (unit.Count == 1) return MarkFailed(unit);

        // 先译左半包再译右半包：既能隔离坏段，又不会把一次失败放大成并发逐段重试。
        var half = unit.Count / 2;
        var left = await TranslateUnitAsync([.. unit.Take(half)], translate, pacer, onInterrupted, cancellationToken)
            .ConfigureAwait(false);
        try
        {
            var right = await TranslateUnitAsync([.. unit.Skip(half)], translate, pacer, onInterrupted, cancellationToken)
                .ConfigureAwait(false);
            return [.. left, .. right];
        }
        catch (Exception error) when (onInterrupted is not null && error is OperationCanceledException or QuotaExhaustedException)
        {
            // 正常合包只报告一次。右半包中断时，已完成的左半包没有机会随原包返回，单独交给断点。
            await onInterrupted(left).ConfigureAwait(false);
            throw;
        }
    }

    private static async Task<IReadOnlyList<DocumentSegment>?> TryTranslateUnitAsync(
        IReadOnlyList<DocumentSegment> unit,
        Func<string, Guid, CancellationToken, Task<string>> translate,
        RequestPacer pacer,
        CancellationToken cancellationToken)
    {
        var text = SegmentBatches.Protect(unit, out var originals);
        var operationId = Guid.NewGuid();
        for (var attempt = 0; attempt < MaxAttempts; attempt++)
        {
            string translated;
            try
            {
                await pacer.WaitAsync(text.Length, cancellationToken).ConfigureAwait(false);
                translated = await translate(text, operationId, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (QuotaExhaustedException)
            {
                throw;
            }
            catch (GatewayResultUnavailableException)
            {
                // 操作已提交但结果不可取，不能再拆包重发，否则可能重复扣费。
                return MarkFailed(unit);
            }
            catch (Exception)
            {
                // v75：传输失败（包括非用户取消的超时）退避后沿用操作号，避免撞同一限流窗口。
                await pacer.WaitAfterFailureAsync(attempt, MaxAttempts, cancellationToken).ConfigureAwait(false);
                continue;
            }

            if (SegmentBatches.TryRestore(unit, translated, originals) is { } done) return done;
            // 已收到译文但无法对齐时必须重新翻译，沿用操作号只会取回同一份错误结果。
            operationId = Guid.NewGuid();
        }

        return null;
    }

    private static IReadOnlyList<DocumentSegment> MarkFailed(IReadOnlyList<DocumentSegment> unit) =>
        [.. unit.Select(segment => segment with { Target = null, Status = SegmentStatus.Failed })];
}
