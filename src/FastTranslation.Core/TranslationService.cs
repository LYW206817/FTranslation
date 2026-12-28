using FastTranslation.Core.Lexicon;

namespace FastTranslation.Core;

/// <summary>
/// 协调 provider 调用：LRU 缓存、交互文本的单飞取消（截图有自己的生命周期）、
/// 空输入直接短路。
/// </summary>
public sealed class TranslationService
{
    private const int CacheCapacity = 500;

    private readonly ITranslationProvider _provider;
    private readonly ILexicon? _lexicon;
    // v184：登录是翻译的前置条件。判定放在服务里而不是各个入口，是因为首页、划词、
    // 截图 OCR 文本三条路最终都汇到这里；连本地词库命中也一起挡住，才谈得上「未登录不能翻译」。
    private readonly Func<bool>? _canTranslate;
    // v248：同一段文字可能同时由截图和划词写入。索引与淘汰顺序同锁更新，一个键只能有一个节点。
    private readonly Lock _cacheGate = new();
    private readonly Dictionary<string, LinkedListNode<CacheEntry>> _cache = new(StringComparer.Ordinal);
    private readonly LinkedList<CacheEntry> _cacheOrder = new();
    private CancellationTokenSource? _inFlight;

    /// <param name="lexicon">本地词库；缺失时所有输入都走在线翻译。</param>
    /// <param name="canTranslate">翻译前置条件；null 表示不设限制（测试与离线工具）。</param>
    public TranslationService(ITranslationProvider provider, ILexicon? lexicon = null, Func<bool>? canTranslate = null)
    {
        _provider = provider;
        _lexicon = lexicon;
        _canTranslate = canTranslate;
    }

    /// <summary>划词与手动输入共用一条交互文本通道。</summary>
    public Task<TranslationResult> TranslateAsync(string text, AppSettings settings, CancellationToken external = default) =>
        TranslateAsync(text, settings, TranslationWorkload.Text, preserveLines: false, external);

    internal Task<TranslationResult> TranslateSelectionAsync(string text, AppSettings settings, CancellationToken cancellationToken) =>
        TranslateAsync(text, settings, TranslationWorkload.Text, preserveLines: true, cancellationToken);

    /// <summary>截图识别出的文字沿用词库、缓存和登录策略，由截图调用方控制取消。</summary>
    public Task<TranslationResult> TranslateScreenshotAsync(string text, AppSettings settings, CancellationToken external = default) =>
        TranslateAsync(text, settings, TranslationWorkload.Screenshot, preserveLines: false, external);

    private Task<TranslationResult> TranslateAsync(string text, AppSettings settings, TranslationWorkload workload,
        bool preserveLines, CancellationToken external)
    {
        Task<TranslationResult> Reject(TranslationError error, string? from = null, string? to = null) =>
            Task.FromResult(new TranslationResult(text, string.Empty, from ?? settings.SourceLanguage,
                to ?? settings.TargetLanguage, settings.Model, 0, false) { Error = error });

        if (_canTranslate is { } canTranslate && !canTranslate())
            return Reject(TranslationError.SignInRequired());

        // 划词长文整篇翻译，保留段落边界参与请求和缓存键，避免与单行文本串用结果。
        var normalized = preserveLines ? NormalizeParagraphs(text) : TextNormalization.Normalize(text);
        if (!TextNormalization.IsMeaningful(normalized))
            return Reject(new TranslationError(TranslationErrorCode.InvalidResponse, "没有可翻译的文本"));
        if (normalized.Length > TranslationRequest.MaxInputLength)
            return Reject(TranslationError.ContentTooLong(normalized.Length, TranslationRequest.MaxInputLength));

        var (source, target) = LanguagePolicy.Resolve(settings.SourceLanguage, settings.TargetLanguage, normalized);
        var request = new TranslationRequest(normalized, LanguageCatalog.ToApiName(source), LanguageCatalog.ToApiName(target), settings.Model)
        {
            Workload = workload
        };

        var cacheKey = $"{request.Model}|{request.SourceLanguage}>{request.TargetLanguage}|{request.Text}";
        if (FindCached(cacheKey) is { } cached)
        {
            // 即时命中也是新的交互输入，之前的慢请求不能在它之后覆盖结果卡。
            ReplaceInteractive(workload);
            return Task.FromResult(cached with { FromCache = true });
        }

        // 已有结果不需要新请求。未命中时，提前取消的输入不能取代正在进行的划词。
        if (external.IsCancellationRequested)
            return Reject(TranslationError.Cancelled(), source, target);

        if (LookupDictionary(normalized, source, target) is { } local)
        {
            ReplaceInteractive(workload);
            Remember(cacheKey, local);
            return Task.FromResult(local);
        }

        var cancellation = CancellationTokenSource.CreateLinkedTokenSource(external);
        ReplaceInteractive(workload, cancellation);
        return RunAsync(request, cacheKey, cancellation);
    }

    private static string NormalizeParagraphs(string text)
    {
        // 与结果卡阅读区统一换行规则，再判断单行，避免 Unicode 分隔符被当成普通空白或丢弃。
        var canonical = text.ReplaceLineEndings("\n");
        if (!canonical.Contains('\n')) return TextNormalization.Normalize(canonical);
        var lines = canonical.Split('\n').Select(TextNormalization.Normalize);
        return System.Text.RegularExpressions.Regex.Replace(string.Join('\n', lines).Trim(), "\n{3,}", "\n\n");
    }

    private TranslationResult? LookupDictionary(string normalized, string source, string target)
    {
        // ECDICT 只提供英汉词条。先查本地既能保留词性与多义项，也不消耗在线额度。
        if (_lexicon is null || target != LanguageCatalog.ChineseCode || source != LanguageCatalog.EnglishCode
            || WordShape.TryNormalize(normalized) is not { } headword)
            return null;

        var started = Environment.TickCount64;
        if (!_lexicon.TryLookup(headword, out var dictionary)) return null;
        return new TranslationResult(normalized, dictionary.Summary, source, target,
            DictionaryEntry.SourceName, Environment.TickCount64 - started, FromCache: false)
        {
            Dictionary = dictionary,
        };
    }

    private void ReplaceInteractive(TranslationWorkload workload, CancellationTokenSource? current = null)
    {
        // v248：OCR 和划词曾互相取消。只有新的交互输入（包括缓存或词库命中）能替代之前的划词。
        if (workload != TranslationWorkload.Text) return;
        var previous = Interlocked.Exchange(ref _inFlight, current);
        try { previous?.Cancel(); }
        catch (ObjectDisposedException)
        {
            // 旧任务可能已在交换后、取消前完成并自行释放，不再需要取消。
        }
    }

    private async Task<TranslationResult> RunAsync(TranslationRequest request, string cacheKey,
        CancellationTokenSource cancellation)
    {
        var token = cancellation.Token;
        try
        {
            var result = await _provider.TranslateAsync(request, token).ConfigureAwait(false);
            if (token.IsCancellationRequested)
            {
                // 已被更新的请求取代：绝不要把过期结果抛给上层
                return result with { Error = TranslationError.Cancelled() };
            }
            if (result.Succeeded) Remember(cacheKey, result);
            return result;
        }
        finally
        {
            // v143：只清除本次调用自己登记的取消源，不碰后来的请求。
            if (request.Workload == TranslationWorkload.Text)
                Interlocked.CompareExchange(ref _inFlight, null, cancellation);
            cancellation.Dispose();
        }
    }

    private TranslationResult? FindCached(string key)
    {
        lock (_cacheGate)
        {
            if (!_cache.TryGetValue(key, out var node)) return null;
            _cacheOrder.Remove(node);
            _cacheOrder.AddLast(node);
            return node.Value.Result;
        }
    }

    private void Remember(string key, TranslationResult result)
    {
        lock (_cacheGate)
        {
            if (_cache.Remove(key, out var previous)) _cacheOrder.Remove(previous);
            _cache[key] = _cacheOrder.AddLast(new CacheEntry(key, result));
            if (_cache.Count > CacheCapacity && _cacheOrder.First is { } oldest)
            {
                _cacheOrder.RemoveFirst();
                _cache.Remove(oldest.Value.Key);
            }
        }
    }

    private readonly record struct CacheEntry(string Key, TranslationResult Result);
}
