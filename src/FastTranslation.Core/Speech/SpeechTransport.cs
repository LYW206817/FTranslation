namespace FastTranslation.Core.Speech;

/// <summary>实时同传事件只传递已配对的双语快照，不依赖供应商事件。</summary>
public enum SpeechTransportKind { Ready, Usage, Error, Caption, Finished }

/// <summary>当前双语片段在整条快照中的两个 UTF-16 起点。默认值表示整条。</summary>
public readonly record struct CaptionStart(int Source, int Target)
{
    /// <summary>识别终稿改写前文后重定位一对旧起点；无法可靠对齐时返回空。</summary>
    public CaptionStart? Relocate(SpeechTranscriptLine previous, string source, string target)
    {
        if (!Fits(previous.Source, previous.Target)) return null;
        var moved = new CaptionStart(Locate(previous.Source, Source, source), Locate(previous.Target, Target, target));
        return moved.Fits(source, target) ? moved : null;

        static int Locate(string previous, int start, string current)
        {
            // 普通追加先于尾部匹配，否则连续说两次同一句会吞掉第一次。
            if (current.StartsWith(previous, StringComparison.Ordinal)) return start;
            // 前文可能变长，先对齐保留下来的后缀；前后都变时不猜，避免重新显示已清空的内容。
            var kept = previous.AsSpan(start);
            if (!kept.IsEmpty && current.AsSpan().EndsWith(kept, StringComparison.Ordinal)) return current.Length - kept.Length;
            return current.AsSpan().StartsWith(previous.AsSpan(0, start), StringComparison.Ordinal) ? start : -1;
        }
    }

    internal bool Fits(string source, string target) =>
        Valid(source, Source) && Valid(target, Target) && (Source < source.Length || Target < target.Length);

    private static bool Valid(string text, int start) =>
        start >= 0 && start <= text.Length && (start == text.Length || !char.IsLowSurrogate(text[start]));
}

/// <summary>一次下行事件;按 Kind 取用相应字段,其余保持默认值。</summary>
public sealed record SpeechTransportEvent(
    SpeechTransportKind Kind,
    int SentenceId = 0,
    string Text = "",
    bool IsFinal = false,
    double Seconds = 0,
    string Code = "",
    string Message = "",
    string Target = "",
    CaptionStart Cue = default,
    string? TargetLanguage = null,
    int? CharsPerSecond = null,
    bool Recovered = false);

/// <summary>
/// 语音会话的传输抽象。接口签名不出现 WebSocket 类型,把「帧怎么说」留给实现;
/// 断连语义用异常表达(发送失败即断线),由协调器统一处理重连。
/// </summary>
public interface ISpeechTransport : IAsyncDisposable
{
    /// <summary>建立连接并发送 start 帧;连接被拒(未登录/额度/停用)以异常结束。</summary>
    Task ConnectAsync(SpeechSessionOptions options, CancellationToken ct = default);

    Task SendAudioAsync(ReadOnlyMemory<byte> pcm, CancellationToken ct = default);

    /// <summary>发送 stop 帧并等待服务端收尾;连接可能已经断开,实现必须吞掉这类失败。</summary>
    Task StopAsync(CancellationToken ct = default);

    event Action<SpeechTransportEvent>? Received;
}
