using System.Net.WebSockets;
using System.Text.Json;

namespace FastTranslation.Server.Gateway;

/// <summary>一条 ASR 发言的已译前缀和未定稿原文。只由本连接的下行循环修改。</summary>
internal sealed class StandardSpeechSentence(int id, string language)
{
    private readonly record struct Segment(string Phrase, int Source, int Target);
    private readonly List<Segment> _ends = [];
    private int _matched;
    private string _failedPhrase = "";
    private string _target = "";

    internal string Text { get; private set; } = "";
    internal int TranslatedThrough => _ends.Count == 0 ? 0 : _ends[^1].Source;
    internal bool IsAligned => _matched == _ends.Count;

    // 识别器有时会收回草稿尾词，只补一个句号。不要为标点单独发请求或替它显示“未翻译”。
    internal bool HasPendingText
    {
        get
        {
            if (TranslatedThrough == 0) return true;
            foreach (var c in Text.AsSpan(TranslatedThrough))
                if (!char.IsWhiteSpace(c) && !char.IsPunctuation(c)) return true;
            return false;
        }
    }

    internal int Update(string text, bool final)
    {
        // v264：停顿符回改会使前后两帧的原文起点不同。各自跳过已译部分，再直接比较未译尾段。
        var previous = IsAligned ? Text.AsSpan(PreviewStart()) : default;
        Text = text;
        AlignSegments();
        if (final || !IsAligned) return TranslatedThrough;
        var start = PreviewStart();
        var end = StandardSpeechBreaks.Find(previous, text, start);
        return end > start ? end : TranslatedThrough;
    }

    private void AlignSegments()
    {
        int offset = 0;
        for (_matched = 0; _matched < _ends.Count; _matched++)
        {
            var part = _ends[_matched];
            int length = StandardSpeechBreaks.MatchBoundary(Text.AsSpan(offset), part.Phrase);
            if (length < 0) break;
            offset += length;
            if (part.Source != offset) _ends[_matched] = part with { Source = offset };
        }
    }

    private int PreviewStart()
    {
        // v263：一次短译失败不能封住整句。旧片段不逐帧重试，新短语稳定后连同未译部分一起发送。
        var skipped = StandardSpeechBreaks.MatchBoundary(Text.AsSpan(TranslatedThrough), _failedPhrase);
        return TranslatedThrough + Math.Max(0, skipped);
    }

    internal void RejectPreview(string phrase)
    {
        // 只换标点不算新短语；保留末词以便判断识别器是否改写了原文。
        var end = phrase.Length;
        while (end > 0 && (char.IsPunctuation(phrase[end - 1]) || char.IsWhiteSpace(phrase[end - 1])))
            end--;
        _failedPhrase = phrase[..end];
    }

    internal void ReconcileFinal()
    {
        // v262：识别器可能把已经稳定的词改写。只退到首个不匹配片段之前，
        // 成功且仍匹配的译文不重译；不确定的草稿不能清掉正在读的中文。
        if (IsAligned) return;
        _ends.RemoveRange(_matched, _ends.Count - _matched);
        _target = _matched == 0 ? "" : _target[.._ends[^1].Target];
    }

    internal void Append(int end, string translation)
    {
        if (string.IsNullOrWhiteSpace(translation)) return;
        var part = translation.Trim();
        if (_target.Length > 0 && language is not ("zh" or "ja") && !char.IsPunctuation(part[0]))
            _target += " ";
        _target += part;
        _failedPhrase = "";
        _ends.Add(new Segment(Text[TranslatedThrough..end], end, _target.Length));
        _matched++;
    }

    internal Task SendAsync(WebSocket client, bool final, CancellationToken ct)
    {
        // 复用完整快照和片段起点：全文能看到新草稿，字幕在下一片有译文前继续显示上一对。
        var index = _ends.Count - (HasPendingText ? 1 : 2);
        var cue = index < 0 ? default : _ends[index];
        var frame = JsonSerializer.Serialize(new
        {
            type = "caption", id, text = Text, target = _target, final,
            sourceStart = cue.Source, targetStart = cue.Target
        });
        return DashScopeSpeechGateway.SendTextAsync(client, frame, ct);
    }
}
