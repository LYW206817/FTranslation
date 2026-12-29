using System.Runtime.InteropServices;

namespace FastTranslation.Core.Speech;

public enum LiveSpeechStatus { Listening, Recognizing, Translating, WaitingForSource, WaitingForBoth, Reconnecting }

/// <summary>只给浮窗提供进度。根据 PCM16 估计连续人声，不能据此丢包、计费或切换连接。</summary>
public sealed class LiveSpeechMonitor
{
    private const int PacketMs = 40;
    private const int QuietMs = 1500;
    private const int WaitingMs = 2800;
    private readonly object _gate = new();
    private int _voicedMs;
    private int _quietMs;
    private int _sinceProgressMs;
    private int _sourceAt;
    private int _targetAt;
    private long _lastSound;
    private int _minimumId;
    private SpeechTranscriptLine? _last;
    private bool _reconnecting;

    public LiveSpeechStatus Status
    {
        get
        {
            lock (_gate)
            {
                if (_reconnecting) return LiveSpeechStatus.Reconnecting;
                if (_voicedMs < 120 || _quietMs >= QuietMs || Environment.TickCount64 - _lastSound >= QuietMs)
                    return LiveSpeechStatus.Listening;
                var source = _voicedMs - _sourceAt >= WaitingMs;
                var target = _voicedMs - _targetAt >= WaitingMs;
                // 配乐会让疑似人声断续。已显示的旧句双路停更时，按经过的音频计时，
                // 仍须至少半个窗口的人声证据。单侧提示继续只累计人声。
                if (source && target || _last is not null && _sinceProgressMs >= WaitingMs &&
                    _voicedMs - Math.Max(_sourceAt, _targetAt) >= WaitingMs / 2)
                    return LiveSpeechStatus.WaitingForBoth;
                if (source) return LiveSpeechStatus.WaitingForSource;
                if (target) return LiveSpeechStatus.Translating;
                return LiveSpeechStatus.Recognizing;
            }
        }
    }

    internal void ObservePacket(ReadOnlySpan<byte> packet)
    {
        var voiced = LikelySpeech(MemoryMarshal.Cast<byte, short>(packet));
        lock (_gate)
        {
            var now = Environment.TickCount64;
            if (voiced && (_quietMs >= QuietMs || now - _lastSound >= QuietMs)) ResetClock();
            // 只跨短停顿计时，不能靠一句话后的长静音凑足等待窗口。
            if (voiced || _voicedMs > 0 && _quietMs < 200)
                _sinceProgressMs = Math.Min(WaitingMs, _sinceProgressMs + PacketMs);
            if (!voiced)
            {
                _quietMs = Math.Min(QuietMs, _quietMs + PacketMs);
                return;
            }
            _lastSound = now;
            _voicedMs += PacketMs;
            _quietMs = 0;
        }
    }

    // 四个 10 ms 子窗检查响度起伏，过零次数排除直流、重低音和部分高频噪声。
    // 混有音乐时只能作粗略判断，仍把原始包完整交给上游。
    private static bool LikelySpeech(ReadOnlySpan<short> samples)
    {
        if (samples.Length != 640) return false;
        long min = long.MaxValue, max = 0;
        var crossings = 0;
        var last = samples[0];
        for (var i = 0; i < samples.Length; i += 160)
        {
            long power = 0;
            foreach (var sample in samples.Slice(i, 160))
            {
                power += sample * sample;
                if ((last ^ sample) < 0) crossings++;
                last = sample;
            }
            min = Math.Min(power, min);
            max = Math.Max(power, max);
        }
        return crossings is >= 8 and <= 220 && max >= 128L * 128 * 160 && max * 4 > min * 5;
    }

    internal void ObserveLine(SpeechTranscriptLine line)
    {
        lock (_gate)
        {
            if (line.SentenceId < _minimumId || line.SentenceId < _last?.SentenceId) return;
            var prior = _last?.SentenceId == line.SentenceId ? _last : null;
            var source = Changed(line.Source, prior?.Source);
            var target = Changed(line.Target, prior?.Target) || source && line.IsSingleLanguage;
            if (source || target) _sinceProgressMs = 0;
            if (source) _sourceAt = _voicedMs;
            if (target) _targetAt = _voicedMs;
            _last = line;
        }
    }

    private static bool Changed(string text, string? prior)
    {
        if (text == prior) return false;
        var start = prior is not null && text.StartsWith(prior, StringComparison.Ordinal) ? prior.Length : 0;
        foreach (var value in text.AsSpan(start))
            if (char.IsLetterOrDigit(value)) return true;
        return false;
    }

    internal void Reset(int minimumId, bool reconnecting = false)
    {
        lock (_gate)
        {
            _minimumId = minimumId;
            _reconnecting = reconnecting;
            _last = null;
            ResetClock();
        }
    }

    private void ResetClock() => _voicedMs = _quietMs = _sinceProgressMs = _sourceAt = _targetAt = 0;
}
