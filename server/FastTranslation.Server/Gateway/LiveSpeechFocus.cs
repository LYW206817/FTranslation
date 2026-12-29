using System.Buffers.Binary;
using System.Numerics;

namespace FastTranslation.Server.Gateway;

/// <summary>单条同传连接的 PCM16 低频抑制。跟随实际音频而非墙钟，暂停和网络等待不累计。</summary>
internal sealed class LiveSpeechFocus
{
    private const int Rate = 16000;
    private const int Window = Rate / 10;
    private const int StallSamples = Rate * 4;
    private const int HoldSamples = Rate;
    private const uint BassHistoryMask = (1u << (HoldSamples / Window)) - 1;
    private const int RepeatedBassWindows = 3;
    private const int MusicWindows = 16;
    private const int ClearWindowsToRelease = 3;
    private const int OnsetSamples = Rate * 2;
    private const int QuietSamples = 2 * Window;
    private const double FadeStep = 1.0 / (Rate / 50);
    private const double MinimumPower = 64 * 64;
    private const double BassDominantRatio = 0.30;
    private const double ClearSpeechRatio = 0.60;
    private const double RecoveryRatio = 0.80;
    private const double OnsetExitRatio = 0.90;
    private const double SpeechGain = 2.0;
    private const double Knee = 24000;

    private int? _speechId;
    private int _withoutCaption;
    private long _processed;
    private int _quiet;
    private int _onset;
    private bool _heardSignal;
    private bool _wasFiltering;
    private int _hold;
    private uint _bassHistory;
    private uint _musicHistory;
    private long _musicUntil;
    private bool _sustainedBass;
    private int _clearWindows;
    private int _samples;
    private double _power;
    private double _filteredPower;
    private double _mix;
    private double _first;
    private double _second;

    internal long? QuietStartMs { get; private set; }
    // 只用于确认切口前的伴奏。最多跨过两秒静音，不把上一连接的音乐证据带进新会话。
    internal bool HasRecentMusic => _processed < _musicUntil;
    internal bool IsFiltering => _mix > 0;

    // PCM 没有重启。只延续声学滤波和短时起声保护，新连接的 VAD 编号及音频时间仍从零开始。
    internal void ContinueAudio(LiveSpeechFocus previous)
    {
        _first = previous._first;
        _second = previous._second;
        _mix = previous._mix;
        _hold = previous._hold;
        _bassHistory = previous._bassHistory;
        _sustainedBass = previous._sustainedBass;
        _clearWindows = previous._clearWindows;
        _onset = previous.IsResumingAfterBass || previous._withoutCaption >= StallSamples
            ? OnsetSamples : previous._onset;
    }

    internal void CaptionArrived() => _withoutCaption = _onset = 0;

    internal void EmptyTurnEnded(int endMs)
    {
        // 空终稿和下一次开口可能在相邻两包之间抵达。按截至此刻实际送出的音频扣除回执延迟。
        var age = _processed + _samples - (long)endMs * Rate / 1000;
        if (age >= -Window && age < OnsetSamples)
            _onset = Math.Max(_onset, OnsetSamples - (int)Math.Max(0, age));
    }

    internal void Process(Span<byte> pcm, int? activeSpeech, bool bypass = false)
    {
        if (activeSpeech != _speechId)
        {
            _speechId = activeSpeech;
            _withoutCaption = 0;
        }

        for (var i = 0; i < pcm.Length; i += 2)
        {
            var sample = BinaryPrimitives.ReadInt16LittleEndian(pcm[i..]);
            var filtered = HighPass(sample);
            _power += sample * sample;
            _filteredPower += filtered * filtered;
            if (++_samples == Window) UpdateFocus();

            // 平滑淡入淡出，普通音频旁路，数字静音不带入滤波器尾音。
            _mix = Math.Clamp(_mix + (_hold > 0 ? FadeStep : -FadeStep), 0, 1);
            if (_hold > 0) _hold--;
            // 旁路组也完整跟踪能量和伴奏，避免同时改变切换策略。
            if (_mix == 0 || sample == 0 || bypass) continue;
            var value = sample + _mix * (Boost(filtered) - sample);
            BinaryPrimitives.WriteInt16LittleEndian(pcm[i..], (short)Math.Round(value));
        }
    }

    private void UpdateFocus()
    {
        TrackOnset();
        // 低频盖过人声时先压伴奏。上游已报开口、持续有声却没有有效字幕时，暂时放宽判据。
        // 不向 VAD 强发 commit，不因纯音乐长时间无字幕而反复重连。
        var audible = _power >= MinimumPower * Window;
        var bass = audible && _filteredPower < _power * BassDominantRatio;
        // 伴奏跨弱拍累计，安静窗只移入 0。原有滤波仍遇静音清零，不能让恢复增益改变切换判据。
        _musicHistory = (_musicHistory << 1) | (bass ? 1u : 0u);
        if (bass && BitOperations.PopCount(_musicHistory) >= MusicWindows) _musicUntil = _processed + OnsetSamples;
        if (audible)
        {
            if (_speechId is not null)
                _withoutCaption = Math.Min(StallSamples, _withoutCaption + Window);
            UpdateBassHold(bass);
        }
        else
        {
            _withoutCaption = 0;
            _hold = 0;
            _bassHistory = 0;
            _sustainedBass = false;
            _clearWindows = 0;
        }

        _power = _filteredPower = 0;
        _samples = 0;
    }

    private void UpdateBassHold(bool bass)
    {
        _bassHistory = ((_bassHistory << 1) | (bass ? 1u : 0u)) & BassHistoryMask;
        _sustainedBass = _sustainedBass ? _bassHistory != 0 : BitOperations.PopCount(_bassHistory) >= RepeatedBassWindows;
        var recovering = _onset > 0 || _speechId is not null && _withoutCaption >= StallSamples;
        if (bass || recovering && _filteredPower < _power * RecoveryRatio)
        {
            _hold = HoldSamples;
            _clearWindows = 0;
            return;
        }

        // 强伴奏中一个重读音节不足以解除抑制。明确清晰的声音仍立即退出，不缓冲 PCM。
        var clear = _filteredPower > _power * ClearSpeechRatio;
        _clearWindows = clear ? Math.Min(ClearWindowsToRelease, _clearWindows + 1) : 0;
        if (_filteredPower > _power * OnsetExitRatio ||
            _onset == 0 && clear && (!_sustainedBass || _clearWindows >= ClearWindowsToRelease))
            _hold = 0;
    }

    private void TrackOnset()
    {
        _processed += Window;
        _onset = Math.Max(0, _onset - Window);
        if (_power < MinimumPower * Window)
        {
            if (_quiet == 0) _wasFiltering = _hold > 0;
            _quiet = Math.Min(OnsetSamples + Window, _quiet + Window);
            if (_heardSignal && _quiet == QuietSamples)
                QuietStartMs = (_processed - _quiet) * 1000 / Rate;
            return;
        }

        // 仅在压制伴奏后短暂静音再起声时放宽门限。普通人声间的停顿不应触发增益。
        if (IsResumingAfterBass) _onset = OnsetSamples;
        _heardSignal = true;
        _quiet = 0;
    }

    private bool IsResumingAfterBass => _wasFiltering && _quiet is >= QuietSamples and <= OnsetSamples;

    private static double Boost(double filtered)
    {
        // 补偿滤掉低频后的音量损失。高峰逐渐压缩到 PCM16 范围，避免翻倍后削平波形。
        var value = filtered * SpeechGain;
        var excess = Math.Abs(value) - Knee;
        if (excess <= 0) return value;
        const double headroom = short.MaxValue - Knee;
        return Math.CopySign(Knee + headroom * excess / (headroom + excess), value);
    }

    private double HighPass(double sample)
    {
        // 16 kHz 下 210 Hz 二阶 Butterworth 高通，保留语音谐波。状态跨包，无需攒音频。
        var scaled = sample * 0.94335348;
        var output = scaled + _first;
        _first = _second - 2 * scaled + 1.88349555 * output;
        _second = scaled - 0.88991837 * output;
        return output;
    }
}
