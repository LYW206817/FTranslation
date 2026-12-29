using System.Text.Json;
using FastTranslation.Server.Storage;

namespace FastTranslation.Server.Gateway;

/// <summary>同传整场共用一笔预留。每条上游独立报告累计 Token，切换不重算保底和取整。</summary>
internal sealed class LiveTranslationUsage(SpeechOptions options, int sessionSeconds, AccountStore store,
    ServerDatabase database, Guid userId, Guid deviceId, Guid quotaId, string speechSource, int rate)
{
    private const int PcmBytesPerSecond = 16000 * 2;
    private const int TokensPerSecond = LiveTranslationOptions.AudioTokensPerSecond;
    private readonly List<Segment> _segments = [];
    private int _audioTokens;
    private int _textTokens;
    private long _cost;
    private int _seconds;
    private long _sentBytes;

    internal long AvailableBytes => (long)sessionSeconds * PcmBytesPerSecond - _sentBytes;

    // 同时存在的旧尾句和新开头可以乱序回执。这里不保留连接、音频或字幕。
    internal sealed class Segment
    {
        internal long SentBytes { get; set; }
        internal bool HasCaption { get; set; }
        internal bool IsConfirmed { get; set; }
        internal int? Audio { get; set; }
        internal int Text { get; set; }
    }

    internal Segment BeginSegment()
    {
        var segment = new Segment();
        _segments.Add(segment);
        return segment;
    }

    internal void Sent(Segment segment, int bytes)
    {
        segment.SentBytes += bytes;
        _sentBytes += bytes;
    }

    internal int? Observe(Segment segment, JsonElement usage)
    {
        if (segment.SentBytes == 0 || usage.ValueKind != JsonValueKind.Object) return null;
        var input = usage.Field("input_tokens_details").Number("audio_tokens");
        var output = usage.Field("output_tokens_details");
        if (output.Number("audio_tokens") > 0) throw new InvalidDataException("Unexpected audio output.");
        var audio = Math.Max(segment.Audio ?? 0, input ?? 0);
        var text = Math.Max(segment.Text, output.Number("text_tokens") ?? usage.Number("output_tokens") ?? 0);
        // 仅合计各段相较本段上次回执的正增量。系统提示的 input_tokens 不能当作音频。
        var totalAudio = (long)_audioTokens + audio - (segment.Audio ?? 0);
        var totalText = (long)_textTokens + text - segment.Text;
        if (totalAudio > int.MaxValue || totalText > int.MaxValue)
            throw new InvalidDataException("Invalid cumulative live usage.");
        var result = Record(Seconds(totalAudio, 0), (int)totalAudio, (int)totalText);
        if (input is not null) segment.Audio = audio;
        segment.Text = text;
        return result;
    }

    internal int? Complete()
    {
        if (_sentBytes == 0) return null;
        // 正常结束且无文字、无回执的片段不收费。仅缺回执且异常中断或已有字幕的片段按已送 PCM 兜底。
        var unreported = _segments.Where(s => s.Audio is null && (s.HasCaption || !s.IsConfirmed))
            .Sum(s => s.SentBytes);
        var seconds = Seconds(_audioTokens, unreported);
        if (seconds == 0 && _textTokens == 0) return null;
        return Record(Math.Max(options.MinSeconds, seconds), _audioTokens, _textTokens);
    }

    private int Seconds(long audio, long unreported)
    {
        const long scale = PcmBytesPerSecond * TokensPerSecond;
        var units = audio * PcmBytesPerSecond + unreported * TokensPerSecond;
        return (int)Math.Min(sessionSeconds, (units + scale - 1) / scale);
    }

    private int? Record(int seconds, int audio, int text)
    {
        var delta = seconds - _seconds;
        if (delta == 0 && audio == _audioTokens && text == _textTokens) return null;
        var cost = options.LiveTranslation.CostMicros(audio, text);
        if (!store.RecordUsage(userId, deviceId, checked(delta * rate),
            LiveTranslationOptions.Model, audio - _audioTokens, text - _textTokens, cost - _cost,
            database.NowUnix, speechSource, reservationId: quotaId, completeReservation: false))
            throw new InvalidOperationException("Speech reservation expired.");
        (_seconds, _audioTokens, _textTokens, _cost) = (seconds, audio, text, cost);
        return delta > 0 ? seconds : null;
    }
}
