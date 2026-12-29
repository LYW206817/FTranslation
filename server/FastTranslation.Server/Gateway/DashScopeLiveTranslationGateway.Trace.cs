using System.Text.Json;

namespace FastTranslation.Server.Gateway;

internal sealed partial class DashScopeLiveTranslationGateway
{
    private bool _musicGuardObserved;

    private void TraceMusicGuard(LiveAudioBreak audio, bool speaking, bool music)
    {
        var blocked = _tail is null && music && _switch.WouldMusicBlock(audio, speaking);
        if (blocked && !_musicGuardObserved)
        {
            var point = trace!.Trial == SpeechTrial.MusicRecovery ? SpeechPoint.MusicAllowed : SpeechPoint.MusicBlocked;
            trace.Mark(new(point, Link: Current.Offset, PcmMs: audio.ElapsedMs, Speaking: speaking));
        }
        _musicGuardObserved = blocked;
    }

    // 请求值和上游回显分开。未回显时不能用请求值冒充确认值。阈值用千分数表示。
    private void TraceConfiguration(JsonElement session)
    {
        var detection = session.Field("audio").Field("input").Field("turn_detection");
        var threshold = detection.Field("threshold");
        int? vad = threshold.ValueKind == JsonValueKind.Number && threshold.TryGetDouble(out var value)
            && value is >= -1 and <= 1 ? (int)Math.Round(value * 1000) : null;
        trace?.Mark(new(SpeechPoint.Configured, Vad: vad, SilenceMs: detection.Number("silence_duration_ms")));
    }

    // 在字幕组装和去重之前观测模型，区分无开口、双空、单侧返回和本地没有下发。
    private void TraceModel(ModelLink link, JsonElement frame, string type)
    {
        var point = type switch
        {
            "input_audio_buffer.speech_started" => SpeechPoint.VadStart,
            "input_audio_buffer.speech_stopped" => SpeechPoint.VadStop,
            "conversation.item.input_audio_transcription.delta" => SpeechPoint.SourceDelta,
            "conversation.item.input_audio_transcription.completed" => SpeechPoint.SourceDone,
            "conversation.item.input_audio_transcription.failed" => SpeechPoint.SpeechFailed,
            "conversation.item.created" => SpeechPoint.Item,
            "response.text.delta" => SpeechPoint.TargetDelta,
            "response.text.done" => SpeechPoint.TargetDone,
            "response.inference_unit_finished" => SpeechPoint.Unit,
            "response.done" => SpeechPoint.ResponseDone,
            "session.finished" => SpeechPoint.ModelFinished,
            "error" => SpeechPoint.ModelError,
            _ => SpeechPoint.ModelOther
        };
        var input = point is SpeechPoint.SourceDelta or SpeechPoint.SourceDone;
        if (input || point is SpeechPoint.TargetDelta or SpeechPoint.TargetDone)
        {
            var field = frame.Field(point switch
            {
                SpeechPoint.SourceDone => "transcript",
                SpeechPoint.TargetDone => "text",
                _ => "delta"
            });
            var value = field.ValueKind == JsonValueKind.String ? field.GetString() : null;
            trace?.Text(point, input ? value : null, input ? null : value, link: link.Offset);
            return;
        }
        var position = point == SpeechPoint.VadStart ? frame.Number("audio_start_ms") : frame.Number("audio_end_ms");
        trace?.Mark(new(point, Link: link.Offset, PcmMs: position, Target: point == SpeechPoint.ResponseDone
            ? ResponseTextLength(frame) : null));
    }

    private static int ResponseTextLength(JsonElement frame) =>
        frame.Field("response").Field("output").Items().SelectMany(item => item.Field("content").Items())
            .Where(part => part.String("type") == "text").Sum(part => part.String("text").Length);
}
