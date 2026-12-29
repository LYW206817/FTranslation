using System.Text;
using System.Text.Json;

namespace FastTranslation.Server.Gateway;

internal sealed record LiveCaption(int Id, string Text, string Target, bool Final, int SourceStart, int TargetStart)
{
    internal bool IsAfterGap { get; init; }
    internal bool HasTextProgress { get; init; } = true;
    internal bool HasTranslationProgress { get; init; }
}

/// <summary>只在上游接收循环内使用；每个连接拥有独立的消息映射和递增句号。</summary>
internal sealed class LiveCaptionAssembler
{
    // 限制上游正文。每侧另有至多一个展示用 LF，不能在最后一个合法字符到来时撤掉已显示的分隔符。
    private const int MaxRawCharacters = 8192;
    private const int MaxPending = 512;
    private const int RecentEvents = 4096;
    private const int MinTurnMs = 320;
    private const int MinGapMs = 300;
    private const int MaxGapMs = 2000;
    private const int GapToleranceMs = 200;
    private readonly Dictionary<string, Sentence> _sources = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Translation> _targets = new(StringComparer.Ordinal);
    private readonly HashSet<string> _finished = new(StringComparer.Ordinal);
    private readonly HashSet<string> _seen = new(StringComparer.Ordinal);
    private readonly Queue<string> _events = new();
    private int _lastId;
    private string? _speakingId;
    private int? _briefEndMs;

    // 恢复计时和字幕共享去重、发言编号。旧句的迟到译文或重放事件不能让新句重新计时。
    internal int LatestSpeechNumber { get; private set; }
    internal int? ActiveSpeechNumber => _speakingId is null ? null : LatestSpeechNumber;
    internal int? EmptyTurnEndMs { get; private set; }

    // 模型偶尔直接给出文字而没有开口事件。未开口时，最新实际识别的项目仍算进展。
    internal bool IsLatestProgress(LiveCaption line) => line.HasTextProgress && line.Id == (ActiveSpeechNumber ?? _lastId);

    internal IEnumerable<LiveCaption> Apply(JsonElement frame, long? quietStartMs = null, LiveAudioBreak? breaks = null)
    {
        if (!TryAcceptEvent(frame.String("event_id"))) yield break;

        var id = frame.String("item_id");
        var type = frame.String("type");
        if (type != "response.done")
        {
            if (Snapshot(ApplyItem(frame, type, id, quietStartMs, breaks)) is { } caption) yield return caption;
            yield break;
        }

        // 一帧可能补齐多条终稿。按输出顺序逐条配对并交付，不提前推进尚未消费的字幕状态。
        foreach (var output in frame.Field("response").Field("output").Items())
        {
            // 某个文本分片缺值时保留整组配对，不能拼出残缺终稿或误报双空。
            var parts = output.Field("content").Items()
                .Where(part => part.String("type") == "text")
                .Select(part => part.Field("text")).ToArray();
            if (parts.Length == 0 || parts.Any(part => part.ValueKind != JsonValueKind.String)) continue;
            var text = string.Concat(parts.Select(part => part.GetString()));
            if (Snapshot(Translate(output.String("id"), text, true)) is { } final)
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

    private Sentence? ApplyItem(JsonElement frame, string type, string id, long? quietStartMs, LiveAudioBreak? breaks)
    {
        switch (type)
        {
            case "input_audio_buffer.speech_started":
                // 同时说话或先返回后一条译文时，字幕顺序仍按开口顺序，而非完成顺序。
                StartSpeech(id, frame.Number("audio_start_ms"), quietStartMs, breaks);
                return null;
            case "input_audio_buffer.speech_stopped":
                // 未带 event_id 的重复开口仍可由编号拦住，停止时只清除活跃标记。
                if (_speakingId == id)
                {
                    _speakingId = null;
                    _sources[id].EndMs = frame.Number("audio_end_ms");
                }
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
                // 两侧明确返回空字符串才能认定空发言。缺值保留配对，等待有效终稿。
                if (frame.Field("transcript") is not { ValueKind: JsonValueKind.String } transcript) return null;
                var completed = Source(id);
                completed?.Complete(completed.Source, transcript.GetString()!);
                return completed;
            case "response.text.delta":
                return Translate(id, frame.String("delta"), false);
            case "response.inference_unit_finished":
                // v225：同一条发言内会有多次推理。此事件只是提示，不能代替双路终稿或凭到达顺序认领别人的片段。
                if (_targets.TryGetValue(id, out var target)) target.Owner?.FinishUnit();
                return null;
            case "response.text.done":
                return frame.Field("text") is { ValueKind: JsonValueKind.String } text
                    ? Translate(id, text.GetString()!, true) : null;
            default:
                return null;
        }
    }

    private void StartSpeech(string id, int? startMs, long? quietStartMs, LiveAudioBreak? breaks)
    {
        if (Source(id) is not { } started || started.Number <= LatestSpeechNumber) return;
        _speakingId = id;
        LatestSpeechNumber = started.Number;
        started.StartMs = startMs;
        // 百炼可能先给旧句空终稿，再把它的尾巴放入下一条的首个推理片。
        // 同时要求两次 VAD 间有间隔且 PCM 静音吻合，不按字幕到达时间猜视频边界。
        // VAD 的停声时间会包含一小段尾部静音，间隔从 PCM 变静时算起。
        if (startMs is int start && EmptyTurnEndMs is int end)
        {
            started.CanBridgeGap = breaks?.Matches(end, start) == true;
            started.CanCarryTail = started.CanBridgeGap || start > end && quietStartMs is long quiet
                && Math.Abs(quiet - end) <= GapToleranceMs && start - quiet is >= MinGapMs and <= MaxGapMs;
        }
        // 间隔处的短促声可能自成一句，或承接前段尾词。只让紧邻的一句继承，不重复触发增益。
        else if (startMs is int next && _briefEndMs is int brief)
            started.CanCarryTail = (long)next - brief is >= 0 and <= GapToleranceMs;
        _briefEndMs = null;
        EmptyTurnEndMs = null;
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
        if (final && target?.Owner is { } owner) owner.Complete(target.Content, text);
        else
        {
            if (!final) target?.Owner?.BeginDelta(text);
            target?.Content.Update(text, final);
        }
        return target?.Owner;
    }

    private LiveCaption? Snapshot(Sentence? sentence)
    {
        if (sentence is null) return null;
        var target = sentence.Target;
        var caption = sentence.Render();
        if (caption.Final && target is not null)
        {
            RememberTurnEnd(sentence, caption);
            if (_speakingId == sentence.Id) _speakingId = null;
            _sources.Remove(sentence.Id);
            _targets.Remove(target.Id);
            _finished.Add(sentence.Id);
            _finished.Add(target.Id);
        }
        var previous = sentence.Last;
        if (caption == previous || caption.Text.Length == 0 && caption.Target.Length == 0) return null;
        // 展示与进度分开。补空格、标点、分行和仅改变 final 都照常交付，不能让恢复时钟归零。
        sentence.Last = caption;
        if (AddsContent(caption.Target, previous?.Target)) return caption with { HasTranslationProgress = true };
        return AddsContent(caption.Text, previous?.Text) ? caption : caption with { HasTextProgress = false };
    }

    private static bool AddsContent(string text, string? prior)
    {
        var previous = prior.AsSpan();
        var current = text.AsSpan();
        // 流式增量只检查新增部分。终稿可能改写前文，比较正文时跳过两侧的标点和空白。
        if (current.StartsWith(previous, StringComparison.Ordinal))
        {
            current = current[previous.Length..];
            previous = [];
        }
        var before = previous.EnumerateRunes();
        foreach (var value in current.EnumerateRunes())
        {
            if (!Rune.IsLetterOrDigit(value)) continue;
            do
            {
                if (!before.MoveNext()) return true;
            } while (!Rune.IsLetterOrDigit(before.Current));
            if (value != before.Current) return true;
        }
        return false;
    }

    private void RememberTurnEnd(Sentence sentence, LiveCaption caption)
    {
        if (sentence.Number != LatestSpeechNumber || sentence.StartMs is not int start || start < 0 ||
            sentence.EndMs is not int end || end <= start) return;
        var empty = caption.Text.Length == 0 && caption.Target.Length == 0;
        if (end - start >= MinTurnMs)
        {
            if (empty) EmptyTurnEndMs = end;
            return;
        }

        // 刚过静音的极短发言里出现未完的多词短语，可能仍属前段。完整短答不传递这个提示。
        if (!sentence.CanBridgeGap) return;
        var source = caption.Text.AsSpan().Trim();
        var target = caption.Target.AsSpan().Trim();
        if (empty || source.Count(' ') >= 2 && !target.IsEmpty &&
            char.IsLetter(source[^1]) && char.IsLetter(target[^1])) _briefEndMs = end;
    }

    private sealed class Sentence(int number, string id)
    {
        private bool _nextUnit;
        private (string Source, string Target)? _beforeFinal;

        internal int Number => number;
        internal string Id => id;
        internal int? StartMs { get; set; }
        internal int? EndMs { get; set; }
        internal bool CanCarryTail { get; set; }
        internal bool CanBridgeGap { get; set; }
        internal Piece Source { get; } = new();
        internal Translation? Target { get; set; }
        internal LiveCaption? Last { get; set; }

        internal void FinishUnit()
        {
            // 只在两侧都有新文字时划边界。一侧漏了增量时宁可延续当前片，不把两路错开。
            _nextUnit = Source.HasText && Target?.Content.HasText == true;
        }

        internal void Complete(Piece side, string text)
        {
            // 只有终稿补出新片时，等两侧均可核对才调整显示起点，正文照常逐帧交付。
            if (_nextUnit && CanCarryTail && Source.Start == 0 && Target is not null && Target.Content.Start == 0)
                _beforeFinal ??= (Source.Text, Target.Content.Text);
            side.Update(text, true);
            if (_beforeFinal is not { } prior || !Source.Final || Target?.Content.Final != true ||
                !Source.Extends(prior.Source) || !Target.Content.Extends(prior.Target)) return;
            Source.SeparateAt(prior.Source);
            Target.Content.SeparateAt(prior.Target);
        }

        internal void BeginDelta(string text)
        {
            // 见语音设计 §6.0。尾片也会有边界；等下一片真正出字再同时推进两个起点，避免空白闪烁。
            if (!_nextUnit || Target is null || Source.Final || Target.Content.Final || string.IsNullOrWhiteSpace(text)) return;
            _nextUnit = false;
            var separate = CanCarryTail && Source.Start == 0 && Target.Content.Start == 0
                && Source.HasBody() && Target.Content.HasBody();
            Source.BeginUnit(separate);
            Target.Content.BeginUnit(separate);
        }

        internal LiveCaption Render()
        {
            var source = Source.Display();
            var target = Target?.Content.Display() ?? (Text: "", Start: 0);
            return new(Number, source.Text, target.Text, Source.Final && Target?.Content.Final == true,
                source.Start, target.Start) { IsAfterGap = CanCarryTail };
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
        private string? _prefix;
        internal string Text { get; private set; } = "";
        internal bool Final { get; private set; }
        internal int Start { get; private set; }
        internal bool HasText => !Text.AsSpan(Start).IsWhiteSpace();

        internal bool HasBody(int offset = 0)
        {
            foreach (var c in Text.AsSpan(offset))
                if (char.IsLetterOrDigit(c)) return true;
            return false;
        }

        internal void BeginUnit(bool separate)
        {
            if (separate) SeparateAt(Text);
            else Start = Text.Length;
        }

        internal void SeparateAt(string prefix)
        {
            _prefix = prefix;
            Start = prefix.Length;
        }

        internal bool Extends(string prefix) =>
            prefix.Length > 0 && Text.Length > prefix.Length && Text.StartsWith(prefix, StringComparison.Ordinal)
            && !SplitsWord(prefix.Length)
            && prefix.Any(char.IsLetterOrDigit) && HasBody(prefix.Length);

        private bool SplitsWord(int at)
        {
            // 终稿可能只是把缩写、连字符单词或小数补完，不能据此推断新片。
            static bool Connector(char c) => c is '\'' or '’' or '-' or '‐' or '‑';
            var left = Text[at - 1];
            var right = Text[at];
            if (char.IsAsciiLetterOrDigit(left) && (char.IsAsciiLetterOrDigit(right) || Connector(right))) return true;
            if (Connector(left) && char.IsAsciiLetterOrDigit(right)) return true;
            var separator = left is '.' or ',' ? at - 1 : at;
            return separator > 0 && separator + 1 < Text.Length && Text[separator] is '.' or ',' &&
                char.IsDigit(Text[separator - 1]) && char.IsDigit(Text[separator + 1]);
        }

        internal (string Text, int Start) Display()
        {
            // 两侧各自在出字时决定分行。对侧迟到或只补标点不能移动本侧的清空位置。
            if (_prefix is not { } prefix || Text == prefix) return (Text, Start);
            if (Start >= prefix.Length && Text.StartsWith(prefix, StringComparison.Ordinal) && HasBody(prefix.Length))
                return (Text.Insert(prefix.Length, "\n"), Start + 1);
            // 已经发过未分行的正文，后续不再插入。终稿重写前缀时同样退回原文。
            _prefix = null;
            return (Text, Start);
        }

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
            if (Text.Length > MaxRawCharacters) throw new InvalidDataException("Caption is too long.");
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
