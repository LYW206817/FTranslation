using System.Buffers.Binary;

namespace FastTranslation.Server.Gateway;

/// <summary>按原始 PCM 时钟核对短暂静音。只保留能量与时间，不改变送给同传的音频。</summary>
internal sealed class LiveAudioBreak
{
    private const int WindowMs = 10;
    private const int Samples = 16000 * WindowMs / 1000;
    private const long FloorEnergy = 8 * 8 * Samples;
    private const long SignalEnergy = 128 * 128 * Samples;
    private const long ResumeEnergy = 64 * 64 * Samples;
    private const int PrepareSilenceMs = 40;
    private const int CutSilenceMs = 80;
    private const int MaxRiseMs = 20;
    private const int MinSilenceMs = 60;
    private const int MaxSilenceMs = 2000;
    private const int SignalRunGapMs = 1000;
    private const int VadToleranceMs = 200;
    private int _samples;
    private long _energy;
    private long _timeMs;
    private long _lastSignalMs = -MaxSilenceMs;
    private long? _quietMs;
    private long _riseDeadlineMs = -1;
    private (long Start, long Resume)? _last;
    private bool _notified;

    internal long ElapsedMs => _timeMs;
    internal long SignalMs { get; private set; }
    internal long SignalRunMs { get; private set; }
    internal bool HasSignal => _timeMs - _lastSignalMs <= 2 * WindowMs;
    // 允许已预备的慢连接跨过包间短停顿。超过硬切口的最长静音后不再占用连接。
    internal bool HasRecentSignal => SignalMs > 0 && _timeMs - _lastSignalMs <= MaxSilenceMs;
    internal bool HasCut { get; private set; }
    // 一包近数字静音足够预备网络，真正交接仍要完整的切口和重新起声。
    internal bool CanPrepareCut => _timeMs <= _riseDeadlineMs ||
        _quietMs is long start && IsAbruptGap(start, PrepareSilenceMs);

    private bool IsAbruptGap(long start, int minimumMs) => start - _lastSignalMs <= 2 * WindowMs &&
        _timeMs - start >= minimumMs && _timeMs - start <= MaxSilenceMs;

    internal void Observe(ReadOnlySpan<byte> pcm)
    {
        HasCut = false;
        var packetStart = _timeMs;
        for (var i = 0; i < pcm.Length; i += 2)
        {
            var sample = BinaryPrimitives.ReadInt16LittleEndian(pcm[i..]);
            _energy += sample * sample;
            if (++_samples < Samples) continue;
            ObserveWindow(packetStart);
            _timeMs += WindowMs;
            _energy = _samples = 0;
        }
    }

    private void ObserveWindow(long packetStart)
    {
        if (_energy <= FloorEnergy)
        {
            _riseDeadlineMs = -1;
            _quietMs ??= _timeMs;
            return;
        }

        // 必须从有声突然降到近数字静音。音量较小的正常停顿仍走原来的长间隔判据。
        if (_quietMs is long start && start - _lastSignalMs <= MinSilenceMs
            && _timeMs - start is >= MinSilenceMs and <= MaxSilenceMs)
        {
            _last = (start, _timeMs);
            _notified = false;
            if (IsAbruptGap(start, CutSilenceMs)) _riseDeadlineMs = Math.Min(start + MaxSilenceMs, _timeMs + MaxRiseMs);
        }
        // 弱起音可跨包。只检查真正起声的这一包是否含旧声，之前的包不扣留也不重放。
        if (_timeMs <= _riseDeadlineMs && _energy >= ResumeEnergy)
        {
            HasCut |= _last is { } gap && gap.Start < packetStart;
            _riseDeadlineMs = -1;
        }
        _quietMs = null;
        if (_energy < SignalEnergy) return;
        if (_timeMs - _lastSignalMs >= SignalRunGapMs) SignalRunMs = 0;
        _lastSignalMs = _timeMs + WindowMs;
        SignalMs += WindowMs;
        SignalRunMs += WindowMs;
    }

    // VAD 可能将停声和再开口标在同一时刻；倒序时间以及其他发言的静音均不认领。
    internal bool Matches(int stop, int start) =>
        _last is { } gap && stop >= 0 && start >= stop &&
        Math.Abs(gap.Start - stop) <= VadToleranceMs && Math.Abs(gap.Resume - start) <= VadToleranceMs;

    // 同一间隔可能产生连续的开口事件。预告只发送一次，不把后来的空片当作新的切换。
    internal bool TryNotify(int? startMs)
    {
        if (_notified || _last is not { } gap || startMs is not int start || start < gap.Start ||
            Math.Abs(gap.Resume - start) > VadToleranceMs) return false;
        _notified = true;
        return true;
    }
}
