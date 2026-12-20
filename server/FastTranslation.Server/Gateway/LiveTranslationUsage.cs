using System.Text.Json;
using FastTranslation.Server.Storage;

namespace FastTranslation.Server.Gateway;

/// <summary>同传上游按模态报告累计 Token，用户沿用语音的秒数额度，两者独立结算。</summary>
internal sealed class LiveTranslationUsage(SpeechOptions options, int sessionSeconds, AccountStore store,
    ServerDatabase database, Guid userId, Guid deviceId, Guid quotaId, string speechSource)
{
    private const int PcmBytesPerSecond = 16000 * 2;
    private int _audioTokens;
    private int _textTokens;
    private long _cost;
    private int _seconds;
    private long _sentBytes;
    private bool _hasUsage;
    internal bool HasCaption { get; set; }

    internal long AvailableBytes => (long)sessionSeconds * PcmBytesPerSecond - _sentBytes;

    internal void Sent(int bytes) => _sentBytes += bytes;

    internal int? Observe(JsonElement usage)
    {
        if (_sentBytes == 0 || usage.ValueKind != JsonValueKind.Object) return null;
        var input = usage.Field("input_tokens_details").Number("audio_tokens");
        var output = usage.Field("output_tokens_details");
        if (output.Number("audio_tokens") > 0) throw new InvalidDataException("Unexpected audio output.");
        if (input is not null) _hasUsage = true;
        var audio = Math.Max(_audioTokens, input ?? 0);
        var text = Math.Max(_textTokens, output.Number("text_tokens") ?? usage.Number("output_tokens") ?? 0);
        // v224：response.done 包含本场累计值，包含系统提示的 input_tokens 不能当作音频。
        var seconds = (int)Math.Ceiling((double)audio / LiveTranslationOptions.AudioTokensPerSecond);
        return Record(Math.Min(sessionSeconds, seconds), audio, text);
    }

    internal int? Complete(bool finished)
    {
        // 有用量用 VAD 后的时长。无回执且异常丢线或已有字幕时，最多按真正送出的 PCM 兜底；
        // 连接预检、空场和正常结束的纯静音不产生保底扣款。
        if (_sentBytes == 0) return null;
        var seconds = _seconds;
        if (!_hasUsage && (HasCaption || !finished))
            seconds = (int)Math.Ceiling((double)_sentBytes / PcmBytesPerSecond);
        if (seconds <= 0 && _textTokens == 0) return null;
        return Record(Math.Max(options.MinSeconds, seconds), _audioTokens, _textTokens);
    }

    private int? Record(int seconds, int audio, int text)
    {
        var delta = seconds - _seconds;
        if (delta == 0 && audio == _audioTokens && text == _textTokens) return null;
        var cost = options.LiveTranslation.CostMicros(audio, text);
        if (!store.RecordUsage(userId, deviceId, checked(delta * options.QuotaCharsPerSecond),
            LiveTranslationOptions.Model, audio - _audioTokens, text - _textTokens, cost - _cost,
            database.NowUnix, speechSource, reservationId: quotaId, completeReservation: false))
            throw new InvalidOperationException("Speech reservation expired.");
        (_seconds, _audioTokens, _textTokens, _cost) = (seconds, audio, text, cost);
        return delta > 0 ? seconds : null;
    }
}
