namespace FastTranslation.Core.Documents;

/// <summary>
/// 按固定间隔放行请求的节流器（v75）。
/// <para>
/// 加它的原因：v75 的 100 页实测里 658 段发出约 658 个请求、峰值 180 RPM，
/// 而 qwen-mt-flash 上游只有 60 RPM、自建网关 40 RPM。撞限流之后重试之间又没有退避，
/// 3 次在毫秒内打完，结果 417 段没译成——限流不是靠重试能穿的墙，只能从源头压住速率。
/// </para>
/// <para>
/// 实现是「上一个请求发出的时刻 + 最小间隔」而不是令牌桶：文档翻译是有限批量的活，
/// 均匀放行比允许突发更省心，也省掉一个会持续跑动的补充计时器。
/// </para>
/// </summary>
internal sealed class RequestPacer
{
    private readonly long _requestIntervalTicks;
    private readonly int _charsPerMinute;
    private readonly TimeSpan _backoffUnit;
    private readonly SemaphoreSlim _slots;
    private long _nextTicks;

    public RequestPacer(int requestsPerMinute, int charsPerMinute)
        : this(requestsPerMinute, charsPerMinute, TimeSpan.FromSeconds(1))
    {
    }

    internal RequestPacer(int requestsPerMinute, int charsPerMinute, TimeSpan backoffUnit)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(requestsPerMinute, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(charsPerMinute, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(backoffUnit, TimeSpan.Zero);
        _requestIntervalTicks = TimeSpan.TicksPerMinute / requestsPerMinute;
        _charsPerMinute = charsPerMinute;
        _backoffUnit = backoffUnit;
        // 初始时刻取「现在」：第一批请求不必先等一个间隔。
        _nextTicks = DateTime.UtcNow.Ticks;
        // 每一批并发（MaxConcurrency = 4）同时进来，靠这把锁排队，谁先到谁先占下一个时间片。
        _slots = new SemaphoreSlim(1, 1);
    }

    /// <summary>
    /// 等到本笔请求可以发出为止再返回，<paramref name="chars"/> 是这次要送上去的字符数；
    /// 取消时抛 <see cref="OperationCanceledException"/>。
    /// </summary>
    public async Task WaitAsync(int chars, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(chars);

        long waitTicks;
        await _slots.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var now = DateTime.UtcNow.Ticks;
            var start = Math.Max(now, _nextTicks);
            // 两个约束都要满足，取更长的那个时间片：请求数约束是固定间隔，
            // 字符量约束按这笔的字数折算（4,000 字符在 24,000/分钟下占 10 秒）。
            var charTicks = chars * TimeSpan.TicksPerMinute / _charsPerMinute;
            _nextTicks = start + Math.Max(_requestIntervalTicks, charTicks);
            waitTicks = start - now;
        }
        finally
        {
            _slots.Release();
        }

        if (waitTicks > 0)
        {
            await Task.Delay(TimeSpan.FromTicks(waitTicks), cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 第 <paramref name="attempt"/> 次失败之后让路：1 秒、2 秒、4 秒……逐次翻倍，
    /// 最后一次不再等（等完就直接放弃了，没必要）。
    /// </summary>
    /// <remarks>
    /// 与 <see cref="WaitAsync"/> 分开：那个管「按规定速率发」，这个管「撞了墙先退一步」。
    /// 限流窗口里的额度是随时间回补的，退避让回补有机会发生。
    /// </remarks>
    public Task WaitAfterFailureAsync(int attempt, int maxAttempts, CancellationToken cancellationToken)
    {
        if (attempt + 1 >= maxAttempts) return Task.CompletedTask;
        var delay = TimeSpan.FromTicks(_backoffUnit.Ticks << Math.Min(attempt, 4));
        return delay > TimeSpan.Zero ? Task.Delay(delay, cancellationToken) : Task.CompletedTask;
    }
}
