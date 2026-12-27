using FastTranslation.Core.Speech;

namespace FastTranslation.App.Speech;

public sealed partial class SpeechWindow
{
    private const long MinimumReadingMs = 1250;
    private const long ConnectorContextMs = 2500;
    private long _presentedAt;
    private SpeechLineRow? _presentedStandard;

    private SpeechLineRow? StandardDisplay(SpeechLineRow current, SpeechLineRow? previous)
    {
        var line = current.Line;
        if (line.IsHistoryOnly || _paused && previous is not null) return previous;
        // 继续采集前保留暂停画面。新一轮收到首个草稿后，不能拿暂停前的译文占位。
        if (line.SentenceId < _sentenceIdOffset) return previous ?? current;
        if (previous?.SentenceId < _sentenceIdOffset) previous = null;
        // 合读后可能补到一个较早的编号。隔断时只撤掉借来的上下文，不把补译切回屏幕。
        if (previous?.ConnectorContextId is int contextId)
        {
            int index = FindLine(previous.SentenceId);
            if (index < 1 || _lines[index - 1].SentenceId != contextId)
                previous = index >= 0 ? _lines[index] : null;
        }
        if (line.IsFinal || !string.IsNullOrWhiteSpace(line.CurrentTarget))
            return WithConnectorContext(IncludeUnseen(current), previous);

        // 当前片段可能仍在听写，MovieText(Cut) 却已经能返回上一对。只取切点后的原文做预览。
        var draft = line.MovieText(line.Cue);
        if (!string.IsNullOrWhiteSpace(draft.Primary)) return current;
        if (!_running && previous is not null) return previous;

        // 新原文只更新底行。下一对到达才整体推进；切点后还有尾词时，同时预览剩余部分。
        var pair = StandardPair(current, previous);
        var hasDraft = draft.Secondary.Any(char.IsLetterOrDigit);
        if (pair is null) return hasDraft ? current : previous;
        var preview = hasDraft ? PreviewText(current, previous, draft.Secondary) : "";
        int? previewId = preview.Length > 0 ? line.SentenceId : null;
        return pair.NextSource == preview && pair.PreviewSentenceId == previewId
            ? pair : pair with { NextSource = preview, PreviewSentenceId = previewId };
    }

    private static string PreviewText(SpeechLineRow current, SpeechLineRow? previous, string draft)
    {
        var line = current.Line;
        var prior = previous?.PreviewSentenceId == line.SentenceId ? previous.NextSource : "";
        if (line.Cue.Source <= current.Cut.Source) return StandardCaptionReading.Preview(draft, prior);
        var translated = line.Source.AsSpan(current.Cut.Source, line.Cue.Source - current.Cut.Source).TrimEnd();
        if (!translated.EndsWith(",")) return StandardCaptionReading.Preview(draft, prior);

        // 译文单独到达会把逗号前的内容升到上行。只在同一发言、前缀一致时对齐，
        // 以免把已经逐字显示的尾词当成整块突现的残词撤下。
        int comma = prior.LastIndexOf(',');
        if (comma > 0 && translated.EndsWith(prior.AsSpan(0, comma + 1), StringComparison.Ordinal))
            prior = prior[(comma + 1)..].TrimStart();
        return StandardCaptionReading.Preview(draft, prior, followsComma: true);
    }

    // 极短的停顿有时把一个连接词单独定稿。只在两条相邻的双语终稿间保留一片
    // 已读上下文。两个原文和两个译文同帧出现，不改全文、不计时等待下一句。
    private SpeechLineRow WithConnectorContext(SpeechLineRow current, SpeechLineRow? previous)
    {
        if (!current.IsFinal || current.Cut != default || current.MovieTargetText.Length == 0
            || !StandardCaptionReading.IsConnector(current.Source) || previous is null)
            return current;
        if (previous.Line == current.Line) return previous;
        // 空识别结果也会消耗编号，但不会进入字幕列表。只允许紧挨当前行的已读终稿，
        // 中间有待译、补译或未翻译行时不能跨过去借用更早的上下文。
        int index = FindLine(current.SentenceId);
        if (index < 1 || _lines[index - 1].Line != previous.Line || !previous.IsFinal || previous.Line.IsHistoryOnly
            || previous.MovieSourceText.Length == 0 || previous.MovieTargetText.Length == 0
            || StandardCaptionReading.IsConnector(previous.Source) || _pagedCaption is not null
            || _presentedStandard?.Line != previous.Line || Environment.TickCount64 - _presentedAt > ConnectorContextMs)
            return current;

        return current with
        {
            ConnectorContextId = previous.SentenceId,
            Movie = new(previous.MovieSourceText.TrimEnd() + "  " + current.MovieSourceText.TrimStart(),
                previous.MovieTargetText.TrimEnd() + "  " + current.MovieTargetText.TrimStart())
        };
    }

    private SpeechLineRow? StandardPair(SpeechLineRow current, SpeechLineRow? previous)
    {
        var line = current.Line;
        // 修订先发仍可信的前缀。它已读过，不能把画面倒回更早的片段。
        if (previous?.SentenceId == line.SentenceId && line.Target.Length < previous.Line.Target.Length
            && previous.Line.Target.StartsWith(line.Target, StringComparison.Ordinal))
            return previous;
        if (!string.IsNullOrWhiteSpace(current.MovieTargetText)) return IncludeUnseen(current);

        // 同一句从单语改判为待译时，不能倒退到更早的句子。
        if (previous?.SentenceId == line.SentenceId && previous.MovieTargetText.Length > 0)
            return previous;
        // 原文可能已经领先数句。取最近有译文的一对，底行始终预览最新发言。
        // 首句还只有原文时，较早编号的译文仍可上屏；显示过译文后不倒退。
        int minimum = previous is { MovieTargetText.Length: > 0 } ? previous.SentenceId : _sentenceIdOffset;
        for (int i = _lines.Count - 2; i >= 0; i--)
        {
            var prior = _lines[i];
            if (prior.SentenceId < minimum) break;
            if (prior.Line.IsHistoryOnly) continue;
            // 已经明确缺译的终稿也是阅读边界，不能越过它重新捞出更早的译文。
            if (prior.IsUntranslated) return null;
            if (string.IsNullOrWhiteSpace(prior.MovieTargetText)) continue;
            if (previous?.Line == prior.Line) return previous;
            return WithConnectorContext(IncludeUnseen(prior), previous);
        }
        return string.IsNullOrWhiteSpace(previous?.MovieTargetText) ? null : previous;
    }

    private void RememberPresentation(SpeechLineRow? row)
    {
        // 草稿增字不会刷新中文的阅读起点。相同译文再次出现时按累计位置区分。
        if (_presentedStandard?.SentenceId != row?.SentenceId ||
            _presentedStandard?.Line.Target.Length != row?.Line.Target.Length ||
            _presentedStandard?.Movie.Primary != row?.Movie.Primary)
            _presentedAt = Environment.TickCount64;
        _presentedStandard = row;
    }

    private CaptionStart RetainShortPair(SpeechLineRow painted, CaptionStart limit)
    {
        // 只保留上一片，不让一串密集回包无限叠加。长段保留原有分页，不拖慢新译文。
        if (painted.Line.Target.Length == 0 || painted.Movie.Primary.Length == 0 ||
            painted.Movie.Secondary.Length == 0 || painted.Line.EndsStandardSentence ||
            Environment.TickCount64 - _presentedAt >= MinimumReadingMs || _pagedCaption is not null)
            return limit;
        var old = painted.Line;
        if (old.Cue.Target < old.Target.Length) return old.Cue;
        var prior = old.MovieText(painted.Cut);
        var source = limit.Source - prior.Secondary.Length;
        var target = limit.Target - prior.Primary.Length;
        return new(source, target);
    }

    private SpeechLineRow IncludeUnseen(SpeechLineRow row)
    {
        // v266：UI 会把同句的多帧合成最后一帧。终稿可能已指向后一片，导致全文完整、
        // 电影字幕却漏掉前一片。只合并本次排版前没显示过的连续双语片段，不排队重播。
        var line = row.Line;
        if (line.Cue.Target <= row.Cut.Target || row.IsUntranslated
            || row.MovieSourceText.Length == 0 || row.MovieTargetText.Length == 0) return row;
        var end = line.Cue.Target == line.Target.Length
            ? line.Cue : new CaptionStart(line.Source.Length, line.Target.Length);
        var start = row.Cut;
        if (_presentedStandard is { } painted && painted.SentenceId == row.SentenceId)
        {
            var old = painted.Line;
            var limit = old.Cue.Target == old.Target.Length
                ? old.Cue : new CaptionStart(old.Source.Length, old.Target.Length);
            if (limit.Target == end.Target)
            {
                // 相同的已译前缀可能不断收到新的尾词；保留合并后的范围，避免只剩最后半句。
                var shown = painted.Movie;
                if (shown.Primary.Length <= row.MovieTargetText.Length || old.Target != line.Target)
                    return row;
                limit = new(limit.Source - shown.Secondary.Length, limit.Target - shown.Primary.Length);
            }
            if (limit.Source < start.Source || limit.Target < start.Target
                || limit.Source >= end.Source || limit.Target >= end.Target
                || !line.Source.AsSpan().StartsWith(old.Source.AsSpan(0, limit.Source), StringComparison.Ordinal)
                || !line.Target.AsSpan().StartsWith(old.Target.AsSpan(0, limit.Target), StringComparison.Ordinal))
                return row;
            start = old.Target.Length < end.Target ? RetainShortPair(painted, limit) : limit;
            if (start.Source < row.Cut.Source || start.Target < row.Cut.Target) return row;
        }
        if (start.Target >= end.Target - row.MovieTargetText.Length) return row;
        return row with { Movie = new(line.Source[start.Source..end.Source], line.Target[start.Target..end.Target]) };
    }
}
