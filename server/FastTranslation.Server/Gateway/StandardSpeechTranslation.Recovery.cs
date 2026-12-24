using System.Net.WebSockets;

namespace FastTranslation.Server.Gateway;

internal sealed partial class StandardSpeechTranslation
{
    // 只在终稿尾译失败后启用。名额用完或已有补译在途时不排队、不挤占下一句的短译。
    private const int MaxRecoveriesPerSession = 3;
    private static readonly TimeSpan RecoveryTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan RecoveryFinishGrace = TimeSpan.FromMilliseconds(250);

    private sealed record Recovery(StandardSpeechSentence Line, Task<Translation> Result,
        CancellationTokenSource Lifetime);

    private Recovery? _recovery;
    private int _recoveries;

    private bool TryRecover(StandardSpeechSentence line, string tail, CancellationToken ct)
    {
        if (_recovery is not null || _recoveries >= MaxRecoveriesPerSession || ct.IsCancellationRequested)
            return false;
        var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _recoveries++;
        _recovery = new Recovery(line, TranslateAsync(tail, Attempt.Recovery, lifetime.Token), lifetime);
        return true;
    }

    // 只有识别下行循环写客户端。补译和短译独立完成，不能先等待某一路再处理另一路。
    internal Task? Pending => (_preview?.Result, _recovery?.Result) switch
    {
        (null, var recovery) => recovery,
        (var preview, null) => preview,
        (var preview, var recovery) => Task.WhenAny(preview, recovery)
    };

    internal async Task CompleteReadyAsync(WebSocket client, CancellationToken ct)
    {
        if (_preview?.Result.IsCompleted == true)
            await CompletePreviewAsync(client, ct).ConfigureAwait(false);
        if (_recovery?.Result.IsCompleted == true)
            await CompleteRecoveryAsync(client, ct).ConfigureAwait(false);
    }

    internal async Task FinishRecoveryAsync(WebSocket client, CancellationToken ct)
    {
        // 上游已经确认结束，收尾不能重新等满一轮补译预算。
        if (_recovery is not { } pending) return;
        pending.Lifetime.CancelAfter(RecoveryFinishGrace);
        await CompleteRecoveryAsync(client, ct).ConfigureAwait(false);
    }

    private async Task CompleteRecoveryAsync(WebSocket client, CancellationToken ct)
    {
        if (_recovery is not { } pending) return;
        _recovery = null;
        using var lifetime = pending.Lifetime;
        var result = await pending.Result.ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        var line = pending.Line;
        line.Append(line.Text.Length, result.Text);
        await line.SendAsync(client, true, !string.IsNullOrWhiteSpace(result.Text), ct).ConfigureAwait(false);
    }

    internal async Task CancelPendingAsync()
    {
        var recovery = _recovery;
        _recovery = null;
        using var lifetime = recovery?.Lifetime;
        lifetime?.Cancel();
        try { await CancelPreviewAsync().ConfigureAwait(false); }
        finally
        {
            if (recovery is not null) await recovery.Result.ConfigureAwait(false);
        }
    }
}
