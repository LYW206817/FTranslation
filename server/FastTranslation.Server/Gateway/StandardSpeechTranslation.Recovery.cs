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
    private CancellationTokenSource? _recoveryDeadline;
    private int _recoveries;

    private bool TryRecover(StandardSpeechSentence line, string tail, CancellationToken ct)
    {
        if (_recovery is not null || _recoveries >= MaxRecoveriesPerSession || ct.IsCancellationRequested
            || _recoveryDeadline?.IsCancellationRequested == true)
            return false;
        var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, _recoveryDeadline?.Token ?? default);
        _recoveries++;
        _recovery = new Recovery(line, TranslateAsync(tail, Attempt.Recovery, lifetime.Token), lifetime);
        return true;
    }

    // 只有识别下行循环写客户端。补译和短译独立完成，不能先等待某一路再处理另一路。
    private Task? ActiveTranslation => _beforePreview == 0 && _preview is not null
        ? _preview.Result : _finals.FirstOrDefault()?.Result;
    internal Task? Pending => (ActiveTranslation, _otherTail, _recovery?.Result) switch
    {
        (null, _, var recovery) => recovery,
        (var head, null, null) => head,
        (var head, null, var recovery) => Task.WhenAny(head, recovery),
        (var head, var tail, null) => Task.WhenAny(head, tail),
        (var head, var tail, var recovery) => Task.WhenAny(head, tail, recovery)
    };

    internal async Task CompleteReadyAsync(WebSocket client, CancellationToken ct)
    {
        if (ActiveTranslation?.IsCompleted == true)
            await AdvanceTranslationAsync(client, ct).ConfigureAwait(false);
        else if (_otherTail?.IsCompleted == true)
            StartNextTranslation(ct);
        if (_recovery?.Result.IsCompleted == true)
            await CompleteRecoveryAsync(client, ct).ConfigureAwait(false);
    }

    private async Task WaitForProgressAsync(WebSocket client, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await Pending!.ConfigureAwait(false);
        await CompleteReadyAsync(client, ct).ConfigureAwait(false);
    }

    internal async Task FinishPendingAsync(WebSocket client, CancellationToken ct)
    {
        _deferred = null;
        // 从上游结束时统一计时。排尾时新产生的补译也只能用剩余宽限。
        _recoveryDeadline = new(RecoveryFinishGrace);
        _recovery?.Lifetime.CancelAfter(RecoveryFinishGrace);
        while (_finals.Count > 0)
            await WaitForProgressAsync(client, ct).ConfigureAwait(false);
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
        using var deadline = _recoveryDeadline;
        using var lifetime = recovery?.Lifetime;
        lifetime?.Cancel();
        try { await Task.WhenAll(CancelPreviewAsync(), CancelFinalsAsync()).ConfigureAwait(false); }
        finally
        {
            if (recovery is not null) await recovery.Result.ConfigureAwait(false);
        }
    }
}
