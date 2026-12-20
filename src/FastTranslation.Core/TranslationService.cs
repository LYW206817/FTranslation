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
        TranslateAsync(text, settings, TranslationWorkload.Text, external);

    /// <summary>截图识别出的文字沿用词库、缓存和登录策略，由截图调用方控制取消。</summary>
    public Task<TranslationResult> TranslateScreenshotAsync(string text, AppSettings settings, CancellationToken external = default) =>
        TranslateAsync(text, settings, TranslationWorkload.Screenshot, external);

    private Task<TranslationResult> TranslateAsync(string text, AppSettings settings, TranslationWorkload workload,
        CancellationToken external)
    {
        if (_canTranslate is { } canTranslate && !canTranslate())
        {
            return Task.FromResult(new TranslationResult(text, string.Empty, settings.SourceLanguage,
                settings.TargetLanguage, settings.Model, 0, false)
            { Error = TranslationError.SignInRequired() });
        }

        var normalized = TextNormalization.Normalize(text);
        if (!TextNormalization.IsMeaningful(normalized))
        {
            return Task.FromResult(new TranslationResult(text, string.Empty, settings.SourceLanguage,
                settings.TargetLanguage, settings.Model, 0, false)
            { Error = new TranslationError(TranslationErrorCode.InvalidResponse, "没有可翻译的文本") });
        }
        if (normalized.Length > TranslationRequest.MaxInputLength)
        {
            return Task.FromResult(new TranslationResult(text, string.Empty, settings.SourceLanguage,
                settings.TargetLanguage, settings.Model, 0, false)
            { Error = TranslationError.ContentTooLong(normalized.Length, TranslationRequest.MaxInputLength) });
        }

        var (source, target) = LanguagePolicy.Resolve(settings.SourceLanguage, settings.TargetLanguage, normalized);
        var request = new TranslationRequest(normalized, LanguageCatalog.ToApiName(source), LanguageCatalog.ToApiName(target), settings.Model)
        {
            Workload = workload
        };

        var cacheKey = $"{request.Model}|{request.SourceLanguage}>{request.TargetLanguage}|{request.Text}";
        if (FindCached(cacheKey) is { } cached)
        {
            // 即时命中也是新的交互输入，之前的慢请求不能在它之后覆盖结果卡。
            if (workload == TranslationWorkload.Text) ReplaceInteractive(null);
            return Task.FromResult(cached with { FromCache = true });
        }

        if (external.IsCancellationRequested)
        {
            return Task.FromResult(new TranslationResult(text, string.Empty, source, target, settings.Model, 0, false)
            { Error = TranslationError.Cancelled() });
        }

        // 单个英文词先查本地词库：词性与多义项是 MT 模型给不出的，本地命中还不需要
        // 网络、不消耗额度。只有「英→中」才成立——ECDICT 是英汉词典，反向查不到。
        if (_lexicon is not null
            && target == LanguageCatalog.ChineseCode
            && source == LanguageCatalog.EnglishCode
            && WordShape.TryNormalize(normalized) is { } headword)
        {
            var lookupStarted = Environment.TickCount64;
            if (_lexicon.TryLookup(headword, out var dictionary))
            {
                var local = new TranslationResult(
                    normalized, dictionary.Summary, source, target,
                    Lexicon.DictionaryEntry.SourceName, Environment.TickCount64 - lookupStarted, FromCache: false)
                {
                    Dictionary = dictionary,
                };
                // 词库命中不建立新的 in-flight，但上一笔在线请求仍要按「最后一次输入赢」
                // 取消；否则它晚到的译文会盖掉这张词典卡。
                if (workload == TranslationWorkload.Text) ReplaceInteractive(null);
                Remember(cacheKey, local);
                return Task.FromResult(local);
            }
        }

        // v248：OCR 文字和划词曾互相取消，导致译图正常却没有文字译文。只替换交互文本的取消源。
        var cancellation = CancellationTokenSource.CreateLinkedTokenSource(external);
        if (workload == TranslationWorkload.Text) ReplaceInteractive(cancellation);
        return RunAsync(request, cacheKey, cancellation);
    }

    private void ReplaceInteractive(CancellationTokenSource? current)
    {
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
