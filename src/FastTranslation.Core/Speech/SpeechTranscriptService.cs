namespace FastTranslation.Core.Speech;

/// <summary>字幕面板上的一行。同传可独立更新原文和译文。</summary>
public sealed partial record SpeechTranscriptLine(int SentenceId, string Source, string Target, bool IsFinal, DateTimeOffset StartedAt)
{
    /// <summary>仅用于电影字幕展示；历史、收尾和去重仍基于完整快照。</summary>
    public CaptionStart Cue { get; init; }

    /// <summary>同传在空发言和实际静音后重新开口。仅作为电影字幕接替提示，不代表确认换片。</summary>
    public bool IsAfterGap { get; init; }

    /// <summary>当前片的原文，可能尚未到达。</summary>
    public string CurrentSource => Source[Cue.Source..];

    /// <summary>当前片的译文，可能尚未到达。</summary>
    public string CurrentTarget => Target[Cue.Target..];

    // 同一发言的前几片可能成功而尾段失败，不能因全文里已有译文就把尾句当成已译。
    internal bool HasUntranslatedTail { get; init; }

    /// <summary>标准补译到达时已出现更新的发言，只回填全文，不能作为下一句的占位字幕。</summary>
    public bool IsHistoryOnly { get; internal init; }

    /// <summary>终稿全部或最后一个片段缺少译文时提示未翻译。</summary>
    public bool IsUntranslated => IsFinal && (HasUntranslatedTail || string.IsNullOrWhiteSpace(Target));
}

/// <summary>语音翻译模式；固定到本轮会话，暂停时不会切换。</summary>
public enum SpeechMode { Live, Standard }

/// <summary>语音会话参数；目标语种只用于译文，不作为识别提示。</summary>
public sealed record SpeechSessionOptions(
    int SourceRate,
    int MaxSentences = 200,
    string LiveTargetLanguage = LiveTargetCodes.Default,
    SpeechMode Mode = SpeechMode.Live, int QuotedCharsPerSecond = SpeechQuotaGate.CharsPerSecond);

/// <summary>保存同传模型的双语快照和片段边界，供字幕与全文共享。</summary>
public sealed class SpeechTranscriptService : IDisposable
{
    private readonly object _gate = new();
    private readonly Dictionary<int, SpeechTranscriptLine> _lines = new();
    private readonly SpeechSessionOptions _options;
    private readonly TimeProvider _time;
    private int _evictedThrough = -1;
    private SortedDictionary<int, SpeechTranscriptLine>? _historyPrefix;
    private bool _disposed;

    /// <summary>任一行更新时在锁外投递快照。</summary>
    public event Action<SpeechTranscriptLine>? LineUpdated;

    public SpeechTranscriptService(SpeechSessionOptions options, TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>按句子编号递增返回当前字幕快照。</summary>
    public IReadOnlyList<SpeechTranscriptLine> Snapshot()
    {
        lock (_gate) return _lines.Values.OrderBy(l => l.SentenceId).ToArray();
    }

    // 浮窗和记录共用同一份已验序快照。只收集被移出浮窗的行，不为每个草稿复制全文。
    internal void EnableHistory()
    {
        lock (_gate) _historyPrefix ??= [];
    }

    internal void DiscardHistory()
    {
        lock (_gate) _historyPrefix = null;
    }

    internal IReadOnlyList<SpeechTranscriptLine> TakeHistory()
    {
        lock (_gate)
        {
            var result = _historyPrefix?.Values.ToList() ?? [];
            _historyPrefix = null;
            result.AddRange(_lines.Values.OrderBy(l => l.SentenceId));
            return result;
        }
    }

    /// <summary>排队到界面线程时，丢弃已经被修订或淘汰的旧快照。</summary>
    public bool IsCurrent(SpeechTranscriptLine line)
    {
        lock (_gate) return !_disposed && Matches(line);
    }

    /// <summary>为一个同传视图创建更新处理器：首个快照立即投递，排队期间同一句只保留最新快照。</summary>
    public Action<SpeechTranscriptLine> CreateLiveDisplayHandler(Action<Action> post, Action<SpeechTranscriptLine> show)
    {
        ArgumentNullException.ThrowIfNull(post);
        ArgumentNullException.ThrowIfNull(show);
        // v230：一批增量可能在同一帧到达。等到界面线程才丢弃旧任务仍会挤占绘制，
        // 所以在投递前按句号合并；不同句号分别保留，不能吞掉前一句迟到的终稿。
        var pending = new Dictionary<int, SpeechTranscriptLine>();
        return line =>
        {
            int id = line.SentenceId;
            lock (_gate)
            {
                if (_disposed || !Matches(line)) return;
                if (!pending.TryAdd(id, line))
                {
                    pending[id] = line;
                    return;
                }
            }
            post(() => Present(id));
        };

        void Present(int id)
        {
            SpeechTranscriptLine? latest;
            lock (_gate)
            {
                // 先取走再离锁绘制，绘制过程中到达的新片可以立刻排队，不能被本次回调扫掉。
                if (!pending.Remove(id, out latest) || _disposed || !Matches(latest)) return;
            }
            show(latest);
        }
    }

    /// <summary>直接显示同传快照。先收到译文时也不等待原文，不触发额外翻译。</summary>
    public void SubmitCaption(int sentenceId, string text, string target, bool final, CaptionStart cue = default,
        bool recovered = false, bool afterGap = false)
    {
        if (string.IsNullOrWhiteSpace(text) && string.IsNullOrWhiteSpace(target)) return;
        // v225：旧网关没有分段提示；跨版本起点不可用时保留两份完整文字，不在半个字符处裁切。
        if (!cue.Fits(text, target)) cue = default;
        SpeechTranscriptLine line;
        lock (_gate)
        {
            if (_disposed || sentenceId < 0) return;
            var archived = sentenceId <= _evictedThrough;
            if (archived && (!final || _historyPrefix is null)) return;
            var previous = archived ? _historyPrefix!.GetValueOrDefault(sentenceId) : _lines.GetValueOrDefault(sentenceId);
            // 终稿不可被重放帧覆盖；不同句号仍允许原样重复说同一句话。
            if (previous is not null && (previous.IsFinal
                || !final && previous.Source == text && previous.Target == target && previous.Cue == cue)) return;
            line = new(sentenceId, text, target, final, previous?.StartedAt ?? _time.GetUtcNow())
            {
                Cue = cue,
                IsAfterGap = afterGap && _options.Mode == SpeechMode.Live,
                HasConfirmedEnding = final && afterGap && previous?.CanKeepEnding(text, target) == true,
                LiveLanguage = _options.LiveTargetLanguage,
                IsStandard = _options.Mode == SpeechMode.Standard,
                IsHistoryOnly = recovered && final && _options.Mode == SpeechMode.Standard
                    && _lines.Keys.Any(id => id > sentenceId),
                HasUntranslatedTail = final && cue.Target > 0 && cue.Source < text.Length
                    && target.AsSpan(cue.Target).IsWhiteSpace()
                    && (_options.Mode == SpeechMode.Standard || text[cue.Source..].Any(char.IsLetterOrDigit)),
                // 界面可合并过时的增量，收到快照时就记录分段，不依赖每一帧都上屏。
                Boundaries = SpeechTranscriptLine.TrackBoundaries(previous, text, target, cue, _options.Mode)
            };
            // 已移出浮窗的发言只在本机记录中补终稿，不能挤掉当前字幕或触发重新上屏。
            if (archived)
            {
                _historyPrefix![sentenceId] = line;
                return;
            }
            _lines[sentenceId] = line;
            if (_lines.Count > _options.MaxSentences)
            {
                _evictedThrough = _lines.Keys.Min();
                _historyPrefix?.Add(_evictedThrough, _lines[_evictedThrough]);
                _lines.Remove(_evictedThrough);
                if (sentenceId == _evictedThrough) return;
            }
        }
        LineUpdated?.Invoke(line);
    }

    public void Dispose()
    {
        // 已经排进界面线程的回调也必须失效。
        lock (_gate) _disposed = true;
    }

    private bool Matches(SpeechTranscriptLine line) =>
        _lines.TryGetValue(line.SentenceId, out var current) && ReferenceEquals(current, line);
}
