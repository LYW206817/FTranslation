using System.Text.Json;

namespace FastTranslation.Server.Gateway;

internal sealed record LiveCaption(int Id, string Text, string Target, bool Final, int SourceStart, int TargetStart);

/// <summary>只在上游接收循环内使用；每个连接拥有独立的消息映射和递增句号。</summary>
internal sealed class LiveCaptionAssembler
{
    private const int MaxCharacters = 8192;
    private const int MaxPending = 512;
    private const int RecentEvents = 4096;
    private readonly Dictionary<string, Sentence> _sources = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Translation> _targets = new(StringComparer.Ordinal);
    private readonly HashSet<string> _finished = new(StringComparer.Ordinal);
    private readonly HashSet<string> _seen = new(StringComparer.Ordinal);
    private readonly Queue<string> _events = new();
    private int _lastId;

    internal IEnumerable<LiveCaption> Apply(JsonElement frame)
    {
        if (!TryAcceptEvent(frame.String("event_id"))) yield break;

        var id = frame.String("item_id");
        var type = frame.String("type");
        if (type != "response.done")
        {
            if (Snapshot(ApplyItem(frame, type, id)) is { } caption) yield return caption;
            yield break;
        }

        // 一帧可能补齐多条终稿。按输出顺序逐条配对并交付，不提前推进尚未消费的字幕状态。
        foreach (var output in frame.Field("response").Field("output").Items())
        {
            var text = string.Concat(output.Field("content").Items()
                .Where(part => part.String("type") == "text").Select(part => part.String("text")));
            if (text.Length > 0 && Snapshot(Translate(output.String("id"), text, true)) is { } final)
                yield return final;
        }
    }

    private bool TryAcceptEvent(string eventId)
    {
        // 同一个词可能真的说两遍。只按事件标识防重放，不能按增量文本去重。
        if (eventId.Length == 0) return true;
        if (!_seen.Add(eventId)) return false;
        _events.Enqueue(eventId);
        if (_events.Count > RecentEvents) _seen.Remove(_events.Dequeue());
        return true;
    }

    private Sentence? ApplyItem(JsonElement frame, string type, string id)
    {
        switch (type)
        {
            case "input_audio_buffer.speech_started":
                // 同时说话或先返回后一条译文时，字幕顺序仍按开口顺序，而非完成顺序。
                Source(id);
                return null;
            case "conversation.item.created":
                var item = frame.Field("item");
                var role = item.String("role");
                if (role == "user") Source(item.String("id"));
                return role == "assistant" ? Bind(item.String("id"), frame.String("previous_item_id")) : null;
            case "conversation.item.input_audio_transcription.delta":
                var sentence = Source(id);
                var delta = frame.String("delta");
                sentence?.BeginDelta(delta);
                sentence?.Source.Update(delta, false);
                return sentence;
            case "conversation.item.input_audio_transcription.completed":
                var completed = Source(id);
                completed?.Source.Update(frame.String("transcript"), true);
                return completed;
            case "response.text.delta":
                return Translate(id, frame.String("delta"), false);
            case "response.inference_unit_finished":
                // v225：同一条发言内会有多次推理。此事件只是提示，不能代替双路终稿或凭到达顺序认领别人的片段。
                if (_targets.TryGetValue(id, out var target)) target.Owner?.FinishUnit();
                return null;
            case "response.text.done":
                return Translate(id, frame.String("text"), true);
            default:
                return null;
        }
    }

    private Sentence? Source(string id)
    {
        if (id.Length == 0 || _finished.Contains(id)) return null;
        if (_sources.TryGetValue(id, out var existing)) return existing;
        // 正常定稿后释放两份正文；异常上游持续只给单边时不能无限积压，也不能猜配。
        if (_sources.Count >= MaxPending) throw new InvalidDataException("Too many unpaired source items.");
        return _sources[id] = new Sentence(++_lastId, id);
    }

    private Translation? Target(string id)
    {
        if (id.Length == 0 || _finished.Contains(id)) return null;
        if (_targets.TryGetValue(id, out var existing)) return existing;
        if (_targets.Count >= MaxPending) throw new InvalidDataException("Too many unpaired target items.");
        return _targets[id] = new Translation(id);
    }

    private Sentence? Bind(string targetId, string sourceId)
    {
        // 见语音设计 §6.0：previous_item_id 在事件顶层。先到的译文要等明确绑定再发给客户端。
        if (Source(sourceId) is not { } source || Target(targetId) is not { } target) return null;
        if (target.Owner is not null && target.Owner != source || source.Target is not null && source.Target != target)
            throw new InvalidDataException("Conflicting live translation items.");
        target.Owner = source;
        source.Target = target;
        return source;
    }

    private Sentence? Translate(string id, string text, bool final)
    {
        var target = Target(id);
        if (!final) target?.Owner?.BeginDelta(text);
        target?.Content.Update(text, final);
        return target?.Owner;
    }

    private LiveCaption? Snapshot(Sentence? sentence)
    {
        if (sentence is null) return null;
        var target = sentence.Target;
        var caption = new LiveCaption(sentence.Number, sentence.Source.Text, target?.Content.Text ?? "",
            sentence.Source.Final && target?.Content.Final == true, sentence.Source.Start, target?.Content.Start ?? 0);
        if (caption.Final && target is not null)
        {
            _sources.Remove(sentence.Id);
            _targets.Remove(target.Id);
            _finished.Add(sentence.Id);
            _finished.Add(target.Id);
        }
        if (caption == sentence.Last || caption.Text.Length == 0 && caption.Target.Length == 0) return null;
        return sentence.Last = caption;
    }

    private sealed class Sentence(int number, string id)
    {
        private bool _nextUnit;

        internal int Number => number;
        internal string Id => id;
        internal Piece Source { get; } = new();
        internal Translation? Target { get; set; }
        internal LiveCaption? Last { get; set; }

        internal void FinishUnit()
        {
            // 只在两侧都有新文字时划边界。一侧漏了增量时宁可延续当前片，不把两路错开。
            _nextUnit = Source.HasText && Target?.Content.HasText == true;
        }

        internal void BeginDelta(string text)
        {
            // 见语音设计 §6.0。尾片也会有边界；等下一片真正出字再同时推进两个起点，避免空白闪烁。
            if (!_nextUnit || Target is null || Source.Final || Target.Content.Final || string.IsNullOrWhiteSpace(text)) return;
            _nextUnit = false;
            Source.Start = Source.Text.Length;
            Target.Content.Start = Target.Content.Text.Length;
        }
    }

    private sealed class Translation(string id)
    {
        internal string Id => id;
        internal Piece Content { get; } = new();
        internal Sentence? Owner { get; set; }
    }

    private sealed class Piece
    {
        internal string Text { get; private set; } = "";
        internal bool Final { get; private set; }
        internal int Start { get; set; }
        internal bool HasText => !Text.AsSpan(Start).IsWhiteSpace();

        internal void Update(string text, bool final)
        {
            if (Final) return;
            // 增量的前导空格属于英文分词；终稿是全文，可能修正之前的识别或翻译。
            if (text.Length > 0)
            {
                // 全文修订可能改变旧片长度。只按未变的前缀或尾片重定位，无法对齐时退回整条而不截错字。
                if (final && Start > 0 && !text.AsSpan().StartsWith(Text.AsSpan(0, Start), StringComparison.Ordinal))
                {
                    var tail = Text.AsSpan(Start);
                    Start = !tail.IsEmpty && text.AsSpan().EndsWith(tail, StringComparison.Ordinal) ? text.Length - tail.Length : 0;
                }
                Text = final ? text : Text + text;
            }
            if (Text.Length > MaxCharacters) throw new InvalidDataException("Caption is too long.");
            Final = final;
        }
    }
}

internal static class LiveMessage
{
    internal static JsonElement Field(this JsonElement root, string key) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty(key, out var value) ? value : default;

    internal static string String(this JsonElement root, string key) =>
        root.Field(key) is { ValueKind: JsonValueKind.String } value ? value.GetString() ?? "" : "";

    internal static int? Number(this JsonElement root, string key) =>
        root.Field(key) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out var tokens) ? tokens : null;

    internal static IEnumerable<JsonElement> Items(this JsonElement value) =>
        value.ValueKind == JsonValueKind.Array ? value.EnumerateArray() : [];
}
