namespace FastTranslation.Server.Gateway;

/// <summary>仅在明确切口或持续语音停滞时尝试换上游。判据和冷却按 PCM 计，首次建连按实际耗时计。</summary>
internal sealed class LiveSwitchPolicy(bool allowMusicRecovery = false)
{
    private const int CooldownMs = 8000;
    private const int RecentWordsMs = 5000;
    private const int MusicWordsMs = 12000;
    private const int AfterMusicCutMs = 6000;
    private const int SlowConnectMs = 400;
    private const int StallMs = 8000;
    private const int MinSignalMs = 6000;
    private const int NoEventStallMs = 12000;
    private const int MinNoEventSignalMs = 9000;
    private const int SpeechGapMs = 500;
    private const int MaxEmptyTurnLagMs = 1500;
    private const int StallLeadMs = 200;
    private long? _lastTextMs;
    private long? _lastTranslationMs;
    private (long Start, long Signal)? _untranslated;
    private bool _recoveringTranslation;
    private long? _stallSinceMs;
    private long? _lastAudioOnlyMs;
    private long _lastModelEventMs;
    private long _signalAtModelEvent;
    private long _lastSpeakingMs;
    private long _lastSpeakingSignalMs;
    private long _signalAtProgress;
    private long _nextAttemptMs = CooldownMs;
    private long _nextPreparationMs;
    private bool _musicCut;
    internal bool CanPrepareWhileSpeaking { get; private set; }
    internal bool HasRetriedStall { get; private set; }

    // 比较同一包在两种条件下的决定，不修改冷却、预备与换线状态。
    internal bool WouldMusicBlock(LiveAudioBreak audio, bool speaking) =>
        audio.ElapsedMs >= _nextAttemptMs && !audio.HasCut &&
        !CanRecover(audio, speaking, true, 0) && CanRecover(audio, speaking, false, 0);

    // 只测首次冷连接。不把模型配置耗时或等待切换放行的时间当作网络慢。
    internal void ObserveColdConnect(TimeSpan elapsed) => CanPrepareWhileSpeaking = elapsed.TotalMilliseconds >= SlowConnectMs;

    internal void SpeechStarted(LiveAudioBreak audio, int? previousEmptyEndMs = null, int? startMs = null)
    {
        // 空终稿之后的开口回执可能迟到。只有两段时间戳相邻、期间确实持续有声才保留计时。
        var gap = audio.ElapsedMs - _lastSpeakingMs;
        var adjacent = previousEmptyEndMs is int end && end >= 0 && startMs is int start &&
            (long)start - end is >= 0 and <= SpeechGapMs && audio.ElapsedMs - start is >= 0 and <= MaxEmptyTurnLagMs &&
            gap <= MaxEmptyTurnLagMs && audio.HasSignal &&
            (audio.SignalMs - _lastSpeakingSignalMs) * StallMs >= gap * MinSignalMs;
        if (_stallSinceMs is null || gap > SpeechGapMs && !adjacent)
        {
            ResetStallWindow(audio);
            _untranslated = null;
        }
        MarkSpeaking(audio);
    }

    private void MarkSpeaking(LiveAudioBreak audio)
    {
        _lastSpeakingMs = audio.ElapsedMs;
        _lastSpeakingSignalMs = audio.SignalMs;
    }

    internal void Progress(LiveAudioBreak audio, bool translated = true)
    {
        ModelEvent(audio);
        // 首次出译文前不能假定单语输出异常。停声后的下一段从新原文重新计时。
        if (translated)
        {
            _lastTranslationMs = audio.ElapsedMs;
            _untranslated = null;
            _recoveringTranslation = false;
        }
        else if (_lastTranslationMs is not null && (_untranslated is null || audio.SignalRunMs < MinSignalMs &&
            audio.ElapsedMs - _lastTextMs > MaxEmptyTurnLagMs))
        {
            _untranslated = (audio.ElapsedMs, audio.SignalMs);
        }
        _lastTextMs = audio.ElapsedMs;
        _lastAudioOnlyMs = null;
        ResetStallWindow(audio);
        if (!_recoveringTranslation) HasRetriedStall = false;
    }

    internal void AudioWithoutTranslation(LiveAudioBreak audio) => _lastAudioOnlyMs = audio.ElapsedMs;

    internal void ModelEvent(LiveAudioBreak audio)
    {
        _lastModelEventMs = audio.ElapsedMs;
        _signalAtModelEvent = audio.SignalMs;
    }

    private void ResetStallWindow(LiveAudioBreak audio)
    {
        _stallSinceMs = audio.ElapsedMs;
        _signalAtProgress = audio.SignalMs;
    }

    internal bool ShouldSwitch(LiveAudioBreak audio, bool speaking, bool music = false)
    {
        var now = audio.ElapsedMs;
        if (speaking) MarkSpeaking(audio);
        if (now < _nextAttemptMs) return false;
        // 模型报新开口时，开头的音频早已送走。只用已确认的近期字幕和当前包的硬切口，
        // 不等下一次 VAD 回执，也不重放之前的声音。
        var cut = audio.HasCut && HasContext(now, music && !speaking);
        _musicCut = cut && !HasContext(now, false);
        if (!cut)
        {
            // 纯音乐、静音或客户端停发不能仅凭时间触发重连。新连接恢复文字前只救一次。
            var guardMusic = music && !allowMusicRecovery;
            if (!CanRecover(audio, speaking, guardMusic, 0)) return false;
            _recoveringTranslation = TranslationStalled(audio, speaking, guardMusic, 0);
            HasRetriedStall = true;
        }
        _nextAttemptMs = now + CooldownMs;
        return true;
    }

    // 提前准备只覆盖网络耗时，不放宽实际切换条件。误判只冷却准备，不能拦截下一次真实切换。
    internal bool ShouldPrepare(LiveAudioBreak audio, bool speaking, bool preparing, bool music = false)
    {
        var now = audio.ElapsedMs;
        if (now < _nextAttemptMs || !preparing && now < _nextPreparationMs) return false;
        var slowLead = CanPrepareWhileSpeaking && (preparing ? audio.HasRecentSignal : audio.HasSignal);
        var likelyCut = audio.CanPrepareCut || slowLead;
        if (!(likelyCut && HasContext(now, music && !speaking)) &&
            !CanRecover(audio, speaking, music && !allowMusicRecovery, StallLeadMs))
            return false;
        if (!preparing) _nextPreparationMs = now + CooldownMs;
        return true;
    }

    // 只有持续重低音且旧发言已停时，才允许已听到的文字跨过较长间奏。纯音乐没有这个前提。
    private bool HasContext(long now, bool music) =>
        _lastTextMs is long last && now - last <= (music ? MusicWordsMs : RecentWordsMs);

    private bool CanRecover(LiveAudioBreak audio, bool speaking, bool music, int leadMs)
    {
        if (HasRetriedStall || !audio.HasSignal) return false;
        if (TranslationStalled(audio, speaking, music, leadMs)) return true;
        if (audio.SignalMs - _signalAtProgress < MinSignalMs) return false;
        var now = audio.ElapsedMs;
        if (speaking) return _stallSinceMs is long progress && now - progress >= StallMs - leadMs;

        if (music) return false;
        // 未收到开口事件时，近期只增加音频用量且确实持续有声，可以作一次恢复。
        if (audio.SignalRunMs >= MinSignalMs && now - (_stallSinceMs ?? 0) >= StallMs - leadMs &&
            _lastAudioOnlyMs is long receipt && now - receipt <= StallMs) return true;
        // 若整条上游在持续有声时完全不回事件，等待更久后也只尝试一次。
        return now - _lastModelEventMs >= NoEventStallMs - leadMs && audio.SignalRunMs >= MinNoEventSignalMs &&
            audio.SignalMs - _signalAtModelEvent >= MinNoEventSignalMs;
    }

    // 必须有持续发言、近期原文及足量信号。仅一侧偏慢、静音或伴奏不换线。
    private bool TranslationStalled(LiveAudioBreak audio, bool speaking, bool music, int leadMs) =>
        speaking && !music && _untranslated is { } pending &&
        audio.ElapsedMs - pending.Start >= NoEventStallMs - leadMs &&
        audio.ElapsedMs - _lastTextMs <= MaxEmptyTurnLagMs &&
        audio.SignalRunMs >= MinNoEventSignalMs && audio.SignalMs - pending.Signal >= MinNoEventSignalMs;

    internal void Switched()
    {
        _lastTranslationMs = null;
        _untranslated = null;
        _lastTextMs = _stallSinceMs = _lastAudioOnlyMs = null;
        _lastSpeakingMs = _lastSpeakingSignalMs = 0;
        _signalAtProgress = 0;
        _lastModelEventMs = _signalAtModelEvent = 0;
        // 间奏后可能只剩几秒口播。只给恢复后的下一处硬切口缩短冷却，停滞判定仍需完整八秒。
        _nextAttemptMs = _musicCut ? AfterMusicCutMs : CooldownMs;
        _musicCut = false;
        _nextPreparationMs = 0;
    }
}
