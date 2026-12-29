using System.Net.WebSockets;
using System.Text.Json;
using FastTranslation.Core.Speech;

namespace FastTranslation.Server.Gateway;

/// <summary>一条 ASR 发言的已译前缀和未定稿原文。只由本连接的下行循环修改。</summary>
internal sealed class StandardSpeechSentence(int id, string language)
{
    internal LocalSpeechTrace? SpeechTrace { get; init; }
    private readonly record struct Segment(Phrase Phrase, int Source, int Target);

    // 原文负责切片，只有送译副本跳过残词。逗号、大小写回改时，已发出和已确认的片段
    // 都按同一规则核对新起点，不能把已过滤的译文套到未过滤的原文上。
    internal readonly record struct Phrase(string Raw, bool FollowsComma)
    {
        private int Skip => FollowsComma ? StandardSpeechBreaks.InterruptedOpening(Raw) : 0;
        internal string Input => Raw[Skip..].Trim();

        internal int Match(string text, int start, out Phrase aligned)
        {
            aligned = this;
            var current = text.AsSpan(start);
            int length = StandardSpeechBreaks.MatchBoundary(current, Raw);
            if (length <= 0) return length;
            bool comma = AfterComma(text, start);
            if (!comma && !FollowsComma) return length;
            bool same = current[..length].SequenceEqual(Raw);
            if (same && comma == FollowsComma) return length;
            aligned = new Phrase(same ? Raw : text.Substring(start, length), comma);
            return aligned.Skip == Skip ? length : -1;
        }
    }

    private readonly List<Segment> _ends = [];
    private int _matched;
    private int _pausedWord;
    private int _stablePhraseEnd;
    private int _joinedDrafts;
    private bool _holdDraftTail;
    private string _failedPhrase = "";
    private string _target = "";

    internal string Text { get; private set; } = "";
    internal string DraftText => (_joinedDrafts > 0 || _holdDraftTail) && _pausedWord > TranslatedThrough
        ? Text[.._pausedWord] : Text;
    internal int TranslatedThrough => _ends.Count == 0 ? 0 : _ends[^1].Source;
    internal int Revision { get; private set; }
    internal bool IsAligned => _matched == _ends.Count;

    // 先由两份草稿选出可发的切点。停顿本身不能触发请求。
    internal bool IsFastBoundary(int end) => end == _stablePhraseEnd || IsImmediateBoundary(end);

    // 连续两帧回改时旧段还未撤销，旧译文的终点可能超出本帧，只有匹配前缀可用。
    private bool IsImmediateBoundary(int end) => MatchedEnd == 0 || end == PhrasePause
        || StandardSpeechBreaks.IsSentenceBoundary(Text.AsSpan(0, end), Text.AsSpan(end))
        // 同一识别编号内也会换句。只加速明确句末之后、已选中且后接从句的完整开头。
        || char.IsAsciiLetter(Text[end - 1]) && StandardSpeechBreaks.LeadsIntoClause(Text.AsSpan(end))
            && StandardSpeechBoundary.EndsSentence(Text.AsSpan(0, MatchedEnd));

    // 只有原来的逗号停顿参与断句及提速。无逗号时的末尾候选只影响草稿显示。
    private int PhrasePause => _pausedWord > 0 && Text.Contains(',') ? _pausedWord : 0;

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
        _stablePhraseEnd = 0;
        // v264：停顿符回改会使前后两帧的原文起点不同。各自跳过已译部分，再直接比较未译尾段。
        var matched = _matched;
        var aligned = IsAligned;
        var previousStart = aligned ? PreviewStart() : MatchedEnd;
        var previous = Text.AsSpan(previousStart);
        UpdateDraftBoundary(text, final, pausedWord, previousStart);
        Text = text;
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

    private void UpdateDraftBoundary(string text, bool final, int pausedWord, int start)
    {
        bool unchanged = !final && pausedWord > start && pausedWord < text.Length
            && char.IsAsciiLetter(text[pausedWord - 1])
            && Text.AsSpan().StartsWith(text.AsSpan(0, pausedWord), StringComparison.Ordinal);
        // 上一帧恰好停在静音词末。本帧的孤立主语或无逗号粘字只暂缓一次显示。
        // 分段、回改和终稿始终使用完整原文。
        bool candidate = unchanged && StandardSpeechPause.PreviewEnd(text) == pausedWord;
        bool previewOnly = candidate && !text.Contains(',');
        _holdDraftTail = candidate && Text.Length == pausedWord && Text.Contains(' ')
            && (previewOnly || char.IsWhiteSpace(text[pausedWord]));
        // 紧贴末词追加的小写字母仍沿用原来的两帧上限。
        bool joined = unchanged && !previewOnly && char.IsAsciiLetterLower(text[pausedWord])
            && (Text.Length == pausedWord || _joinedDrafts == 1 && _pausedWord == pausedWord);
        _joinedDrafts = joined ? _joinedDrafts + 1 : 0;
        _pausedWord = pausedWord;
    }

    private int FindBoundary(ReadOnlySpan<char> previous, int start)
    {
        int end = StandardSpeechBreaks.Find(previous, Text, start, PhrasePause, out int movedFrom);
        // 词组边界调整只改变本帧送出的内容。原切点已有快速发送资格时随它一起移动。
        bool keepFast = movedFrom > start && IsImmediateBoundary(movedFrom);
        bool stable = end > start && start == TranslatedThrough && _joinedDrafts == 0
            && (IsStablePhrase(previous, start, end) || movedFrom > start && IsStablePhrase(previous, start, movedFrom));
        _stablePhraseEnd = keepFast || stable ? end : 0;
        if (_joinedDrafts == 0 || end <= start) return end;
        // 不让逗号先把残词甩给下句。已完整的前一句仍可直接发出。
        if (end > _pausedWord || (Text[end - 1] == ',' &&
            StandardSpeechBreaks.IsArticleAndConjunction(Text.AsSpan(end, _pausedWord - end))))
            return start;
        return end;
    }

    private bool IsStablePhrase(ReadOnlySpan<char> previous, int start, int end) =>
        StandardSpeechBreaks.IsStablePhraseBreak(Text.AsSpan(start, end - start),
            previous[(end - start)..], Text.AsSpan(end), StandardSpeechBoundary.EndsSentence(Text.AsSpan(0, start)));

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
            int length = part.Phrase.Match(Text, offset, out var aligned);
            if (length < 0) break;
            offset += length;
            if (part.Source != offset || aligned != part.Phrase)
                _ends[_matched] = part with { Source = offset, Phrase = aligned };
        }
    }

    private int PreviewStart()
    {
        // v263：一次短译失败不能封住整句。旧片段不逐帧重试，新短语稳定后连同未译部分一起发送。
        var skipped = StandardSpeechBreaks.MatchBoundary(Text.AsSpan(TranslatedThrough), _failedPhrase);
        return TranslatedThrough + Math.Max(0, skipped);
    }

    private static bool AfterComma(string text, int start) => text.AsSpan(0, start).TrimEnd().EndsWith(",");

    internal Phrase Untranslated(int end) => new(Text[TranslatedThrough..end], AfterComma(Text, TranslatedThrough));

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
        _ends.Add(new Segment(Untranslated(end), end, _target.Length));
        _matched++;
    }

    internal Task SendAsync(WebSocket client, bool final, CancellationToken ct) =>
        SendAsync(client, final, false, ct);

    internal async Task SendAsync(WebSocket client, bool final, bool recovered, CancellationToken ct)
    {
        // 复用完整快照和片段起点：全文能看到新草稿，字幕在下一片有译文前继续显示上一对。
        var index = _ends.Count - (HasPendingText ? 1 : 2);
        var cue = index < 0 ? default : _ends[index];
        var frame = JsonSerializer.Serialize(new
        {
            type = "caption", id, text = final ? Text : DraftText, target = _target, final, recovered,
            sourceStart = cue.Source, targetStart = cue.Target
        });
        await DashScopeSpeechGateway.SendTextAsync(client, frame, ct).ConfigureAwait(false);
        SpeechTrace?.Text(SpeechPoint.CaptionOut, final ? Text : DraftText, _target, id, final);
    }
}
