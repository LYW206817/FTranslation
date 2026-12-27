using System.Net.WebSockets;
using System.Text.Json;

namespace FastTranslation.Server.Gateway;

internal sealed partial class StandardSpeechTranslation
{
    // 连续短答允许两条独立请求重叠，按识别顺序回写。积压时限制内存和并发。
    private const int MaxConcurrentTranslations = 2;
    // 两个 1.5 秒请求窗口内，即使每 200 毫秒断句也能继续收原文。极端积压时背压，不丢终稿。
    private const int MaxPendingFinals = 16;
    private sealed class FinalCaption(StandardSpeechSentence line)
    {
        internal StandardSpeechSentence Line { get; } = line;
        internal string Tail { get; set; } = "";
        internal Task<Translation>? Result { get; set; }
    }

    private readonly List<FinalCaption> _finals = new(MaxPendingFinals);
    private CancellationTokenSource? _finalLifetime;
    private Task? _otherTail;
    private int _beforePreview;
    private int? _progress;
    internal bool TailTruncated { get; private set; }

    private async Task EnqueueFinalAsync(WebSocket client, StandardSpeechSentence line, CancellationToken ct)
    {
        // 只缩短一次冷启动等待，后面的终稿不能重置首条的超时。
        if (_finals.Count == 0 && _preview is { Cold: true } cold) cold.Lifetime.CancelAfter(TranslationTimeout);
        while (_finals.Count >= MaxPendingFinals)
            await WaitForProgressAsync(client, ct).ConfigureAwait(false);
        _finals.Add(new(line));
        StartNextTranslation(ct);
    }

    private void StartNextTranslation(CancellationToken ct)
    {
        if (ct.IsCancellationRequested) return;
        // 同句的提前翻译还可能改变切点；只能提前处理其他已定稿的独立发言。
        // 预译回包仍需对齐，保留它的名额接续同句尾段。否则后句可能抢满两路。
        _otherTail = null;
        int available = MaxConcurrentTranslations - (_preview is null ? 0 : 1);
        foreach (var pending in _finals)
        {
            var line = pending.Line;
            if (line == _preview?.Sentence) continue;
            if (pending.Result is null)
            {
                line.TrimMismatchedSuffix();
                pending.Tail = line.Text.Length <= MaxSentenceChars && line.HasPendingText
                    ? line.Untranslated(line.Text.Length).Input : "";
                _finalLifetime ??= CancellationTokenSource.CreateLinkedTokenSource(ct);
                pending.Result = TranslateAsync(pending.Tail, Attempt.Final, _finalLifetime.Token);
            }
            // 先完成的后句只等待写出，不占请求名额。第二路先返回时也要唤醒接收循环。
            if (pending.Result.IsCompleted) continue;
            if (pending.Result != ActiveTranslation) _otherTail = pending.Result;
            if (--available == 0) break;
        }
        if (available > 0 && _preview is null && _deferred is { } draft)
        {
            // 只重算最新两份草稿的稳定切点，保留原本的音频时间与短译限频。
            _deferred = null;
            TryPreview(draft.Line, draft.Line.FindStableTail(draft.Previous), draft.AudioSent, ct);
        }
    }

    private async Task AdvanceTranslationAsync(WebSocket client, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (_beforePreview == 0 && _preview is { } preview)
        {
            _preview = null;
            await ApplyPreviewAsync(client, preview, ct).ConfigureAwait(false);
        }
        else if (_finals.Count > 0)
        {
            var pending = _finals[0];
            var result = await pending.Result!.ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            _finals.RemoveAt(0);
            if (_beforePreview > 0) _beforePreview--;
            if (_recovery?.Result.IsCompleted == true)
                await CompleteRecoveryAsync(client, ct).ConfigureAwait(false);
            var line = pending.Line;
            if (StopDeadline.IsCancellationRequested && pending.Tail.Length > 0 && string.IsNullOrWhiteSpace(result.Text))
                TailTruncated = true;
            if (!result.Retryable || !TryRecover(line, pending.Tail, ct))
            {
                line.Append(line.Text.Length, result.Text);
                await line.SendAsync(client, true, ct).ConfigureAwait(false);
            }
            await FlushProgressAsync(client, ct).ConfigureAwait(false);
        }
        StartNextTranslation(ct);
    }

    private async Task CancelFinalsAsync()
    {
        if (_finalLifetime is null) return;
        using var lifetime = _finalLifetime;
        _finalLifetime = null;
        lifetime.Cancel();
        await Task.WhenAll(_finals.Select(f => f.Result).OfType<Task<Translation>>()).ConfigureAwait(false);
    }

    // 账本已按识别进度结算。累计回执跟在当前终稿之后，不能因旧译文晚到而让用量倒退。
    internal Task ReportProgressAsync(WebSocket client, int seconds, CancellationToken ct)
    {
        _progress = seconds;
        return _finals.Count == 0 ? FlushProgressAsync(client, ct) : Task.CompletedTask;
    }

    private Task FlushProgressAsync(WebSocket client, CancellationToken ct)
    {
        if (_progress is not { } seconds) return Task.CompletedTask;
        _progress = null;
        return DashScopeSpeechGateway.SendTextAsync(client, JsonSerializer.Serialize(new { type = "usage", seconds }), ct);
    }
}
