using System.Globalization;
using System.Text.Json.Serialization;

namespace FastTranslation.Core.Speech;

/// <summary>一段文本的起点是从本轮首次采集起、不含暂停的时长。单语只影响双语排版。</summary>
public sealed record SpeechHistoryLine(TimeSpan Offset, string Source, string Target,
    [property: JsonPropertyName("Single")] bool IsSingleLanguage)
{
    /// <summary>双语视图沿用浮窗规则，同语种优先保留原话。单独查看时仍读原始两路。</summary>
    public CaptionText Bilingual() => SpeechTranscriptLine.Pair(Source.Trim(), Target.Trim(), IsSingleLanguage);
}

/// <summary>一轮语音的本机数据。没有音频、访问令牌、设备或网关请求。</summary>
public sealed record SpeechRecord(Guid Id, DateTimeOffset StartedAt, TimeSpan Duration, SpeechMode Mode,
    string TargetLanguage, string Title, IReadOnlyList<SpeechHistoryLine> Lines)
{
    public const int MaxTitleLength = 80;

    public SpeechRecordSummary Summary(string query = "")
    {
        var first = Lines[0];
        var preview = string.IsNullOrWhiteSpace(first.Source) ? first.Target : first.Source;
        if (query.Length > 0)
        {
            foreach (var line in Lines)
            {
                if (line.Source.Contains(query, StringComparison.OrdinalIgnoreCase)) { preview = line.Source; break; }
                if (line.Target.Contains(query, StringComparison.OrdinalIgnoreCase)) { preview = line.Target; break; }
            }
        }
        return new(Id, StartedAt, Duration, Mode, TargetLanguage, Title, Shorten(preview, 108), DetectSource());
    }

    // 只用原文生成语言标签，避免搜索命中的译文改变标签。限制采样量，不随长会话逐字重扫。
    private string DetectSource()
    {
        string? source = null;
        foreach (var line in Lines.Take(24))
        {
            var sample = line.Source;
            var language = SourceLanguageDetector.Detect(sample[..Math.Min(180, sample.Length)]);
            if (!language.IsConfident) continue;
            if (source is not null && source != language.Code) return "multi";
            source = language.Code;
        }
        return source ?? "auto";
    }

    public bool Matches(string query) => Title.Contains(query, StringComparison.OrdinalIgnoreCase)
        || Lines.Any(line => line.Source.Contains(query, StringComparison.OrdinalIgnoreCase)
            || line.Target.Contains(query, StringComparison.OrdinalIgnoreCase));

    internal static string FirstTitle(SpeechHistoryLine line)
    {
        var text = (line.IsSingleLanguage || string.IsNullOrWhiteSpace(line.Target) ? line.Source : line.Target).Trim();
        var end = text.AsSpan().IndexOfAny("。！？!?\r\n".AsSpan());
        return Shorten(end > 0 ? text[..end] : text, 36);
    }

    private static string Shorten(string value, int length)
    {
        var text = value.Trim();
        if (text.Length > length)
        {
            // 不在代理对、组合音标或多码位表情的中间截断。
            var start = 0;
            while (start < text.Length)
            {
                var next = start + StringInfo.GetNextTextElementLength(text, start);
                if (next > length) break;
                start = next;
            }
            text = text[..start] + "…";
        }
        return text.ReplaceLineEndings(" ");
    }
}

public sealed record SpeechRecordSummary(Guid Id, DateTimeOffset StartedAt, TimeSpan Duration,
    SpeechMode Mode, string TargetLanguage, string Title, string Preview, string SourceLanguage = "auto");

/// <summary>
/// 在采集真正开始时创建。连接停止计时后仍会收到尾句，等收尾完成再读快照。
/// 同一轮暂停/恢复会重新分配句号，每段按连接各自排序。
/// </summary>
public sealed class SpeechHistorySession(SpeechMode mode, string targetLanguage, TimeProvider? clock = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly List<Part> _parts = [];
    private bool _finished;
    private sealed record Part(SpeechTranscriptService Transcript, DateTimeOffset Start, long Timestamp)
    {
        internal TimeSpan? Duration { get; set; }
    }

    /// <summary>每次启动或恢复后、首次送音前调用。</summary>
    public void BeginPart(SpeechTranscriptService transcript)
    {
        ArgumentNullException.ThrowIfNull(transcript);
        if (_finished || _parts.LastOrDefault() is { Duration: null })
            throw new InvalidOperationException("The previous speech part must be stopped first.");
        transcript.EnableHistory();
        _parts.Add(new(transcript, _clock.GetUtcNow(), _clock.GetTimestamp()));
    }

    /// <summary>暂停或结束时停止计时，重复调用不延长时长。</summary>
    public void StopClock()
    {
        if (_parts.LastOrDefault() is not { Duration: null } part) return;
        part.Duration = _clock.GetElapsedTime(part.Timestamp);
    }

    /// <summary>关闭自动保存后释放已保留的内容，不影响浮窗显示。</summary>
    public void Discard()
    {
        _finished = true;
        foreach (var part in _parts) part.Transcript.DiscardHistory();
        _parts.Clear();
    }

    /// <summary>所有连接退出后仅消费一次；空会话、已放弃的会话不生成文件。</summary>
    public SpeechRecord? Complete()
    {
        if (_finished || _parts.Count == 0) return null;
        _finished = true;
        StopClock();
        var duration = TimeSpan.Zero;
        var lines = new List<SpeechHistoryLine>();
        foreach (var part in _parts)
        {
            AppendPart(part, duration, lines);
            duration += part.Duration!.Value;
        }
        var started = _parts[0].Start;
        _parts.Clear();
        return lines.Count == 0 ? null : new(Guid.NewGuid(), started, duration, mode,
            targetLanguage, SpeechRecord.FirstTitle(lines[0]), lines);
    }

    private static void AppendPart(Part part, TimeSpan elapsed, List<SpeechHistoryLine> lines)
    {
        var previous = TimeSpan.Zero;
        foreach (var line in part.Transcript.TakeHistory())
        {
            // 回包可能乱序，也可能在「结束」之后才第一次到达，时间戳不要倒退或越过本段。
            var ticks = Math.Clamp((line.StartedAt - part.Start).Ticks, previous.Ticks, part.Duration!.Value.Ticks);
            previous = TimeSpan.FromTicks(ticks);
            foreach (var (source, target, single) in line.HistoryPairs())
            {
                if (string.IsNullOrWhiteSpace(source) && string.IsNullOrWhiteSpace(target)) continue;
                lines.Add(new(elapsed + previous, source, target, single));
            }
        }
    }
}
