using System.Net.WebSockets;
using System.Text.Json;

namespace FastTranslation.Server.Gateway;

/// <summary>一条 ASR 发言的已译前缀和未定稿原文。只由本连接的下行循环修改。</summary>
internal sealed class StandardSpeechSentence(int id, string language)
{
    private readonly record struct Segment(string Phrase, int Source, int Target);
    private readonly List<Segment> _ends = [];
    private int _matched;
    private int _pausedWord;
    private int _joinedDrafts;
    private string _failedPhrase = "";
    private string _target = "";

    internal string Text { get; private set; } = "";
    internal string DraftText => _joinedDrafts > 0 && _pausedWord > TranslatedThrough ? Text[.._pausedWord] : Text;
    internal int TranslatedThrough => _ends.Count == 0 ? 0 : _ends[^1].Source;
    internal int Revision { get; private set; }
    internal bool IsAligned => _matched == _ends.Count;

    // 先由两份草稿选出可发的切点。停顿本身不能触发请求。
    internal bool IsFastBoundary(int end) => TranslatedThrough == 0 || end == _pausedWord
        || StandardSpeechBreaks.IsSentenceBoundary(Text.AsSpan(0, end), Text.AsSpan(end));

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

    internal int Update(string text, bool final, int pausedWord)
    {
        // v264：停顿符回改会使前后两帧的原文起点不同。各自跳过已译部分，再直接比较未译尾段。
        var matched = _matched;
        var aligned = IsAligned;
        var previousStart = aligned ? PreviewStart() : MatchedEnd;
        var previous = Text.AsSpan(previousStart);
        // 静音横跨上帧的最后一个词，新帧却紧贴它追加字母。只暂缓未确认的后缀，
        // 最多两帧。回改对齐仍用完整原文，遇到正常词界或终稿立即恢复。
        bool joined = !final && pausedWord > previousStart && pausedWord < text.Length
            && (Text.Length == pausedWord || _joinedDrafts == 1 && _pausedWord == pausedWord)
            && char.IsAsciiLetter(text[pausedWord - 1]) && char.IsAsciiLetterLower(text[pausedWord])
            && Text.AsSpan().StartsWith(text.AsSpan(0, pausedWord), StringComparison.Ordinal);
        _joinedDrafts = joined ? _joinedDrafts + 1 : 0;
        Text = text;
        _pausedWord = pausedWord;
        AlignSegments();
        if (final) return TranslatedThrough;
        if (!IsAligned)
        {
            // 一帧的误改可能自行恢复。两帧都在同一片失配、修订内容已有稳定切点时，
            // 只撤销从这片开始的译文。不能等整条发言结束才恢复短译。
            if (aligned || matched != _matched) return TranslatedThrough;
            var boundary = FindBoundary(previous, MatchedEnd);
            if (boundary <= MatchedEnd) return TranslatedThrough;
            TrimMismatchedSuffix();
            return boundary;
        }
        if (!aligned) return TranslatedThrough;
        var start = PreviewStart();
        var end = FindBoundary(previous, start);
        return end > start ? end : TranslatedThrough;
    }

    private int FindBoundary(ReadOnlySpan<char> previous, int start)
    {
        var end = StandardSpeechBreaks.Find(previous, Text, start, _pausedWord);
        if (_joinedDrafts == 0 || end <= start) return end;
        // 不让逗号先把残词甩给下句。已完整的前一句仍可直接发出。
        if (end > _pausedWord || (Text[end - 1] == ',' &&
            StandardSpeechBreaks.IsArticleAndConjunction(Text.AsSpan(end, _pausedWord - end))))
            return start;
        return end;
    }

    internal int FindStableTail(string previous)
    {
        if (!IsAligned) return TranslatedThrough;
        var start = PreviewStart();
        // 仅在上一帧也含有这段已译前缀时再切分。回改和失败不触发原地重试。
        if (!previous.AsSpan().StartsWith(Text.AsSpan(0, start), StringComparison.Ordinal))
            return TranslatedThrough;
        var end = FindBoundary(previous.AsSpan(start), start);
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

    private int MatchedEnd => _matched == 0 ? 0 : _ends[_matched - 1].Source;

    internal void TrimMismatchedSuffix()
    {
        // v262：识别器可能把已经稳定的词改写。只退到首个不匹配片段之前，
        // 成功且仍匹配的译文不重译；不确定的草稿不能清掉正在读的中文。
        if (IsAligned) return;
        Revision++;
        _failedPhrase = "";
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

    internal Task SendAsync(WebSocket client, bool final, CancellationToken ct) =>
        SendAsync(client, final, false, ct);

    internal Task SendAsync(WebSocket client, bool final, bool recovered, CancellationToken ct)
    {
        // 复用完整快照和片段起点：全文能看到新草稿，字幕在下一片有译文前继续显示上一对。
        var index = _ends.Count - (HasPendingText ? 1 : 2);
        var cue = index < 0 ? default : _ends[index];
        var frame = JsonSerializer.Serialize(new
        {
            type = "caption", id, text = final ? Text : DraftText, target = _target, final, recovered,
            sourceStart = cue.Source, targetStart = cue.Target
        });
        return DashScopeSpeechGateway.SendTextAsync(client, frame, ct);
    }
}
