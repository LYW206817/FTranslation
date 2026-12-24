using System.Net.WebSockets;
using System.Text.Json;
using FastTranslation.Core;
using FastTranslation.Server.Domain;
using FastTranslation.Server.Storage;

namespace FastTranslation.Server.Gateway;

internal interface IStandardSpeechConnector
{
    Task<WebSocket> ConnectAsync(SpeechOptions options, string apiKey, CancellationToken ct);
}

internal sealed class StandardSpeechConnector : IStandardSpeechConnector
{
    public async Task<WebSocket> ConnectAsync(SpeechOptions options, string apiKey, CancellationToken ct)
    {
        var ws = new ClientWebSocket();
        try
        {
            ws.Options.SetRequestHeader("Authorization", "Bearer " + apiKey);
            if (options.WorkspaceId.Length > 0)
                ws.Options.SetRequestHeader("X-DashScope-Workspace", options.WorkspaceId);
            await ws.ConnectAsync(new Uri(options.WsUrl), ct).ConfigureAwait(false);
            return ws;
        }
        catch
        {
            ws.Dispose();
            throw;
        }
    }
}

internal sealed partial class StandardSpeechTranslation(DashScopeGateway upstream, AccountStore store, ServerDatabase database,
    Guid userId, Guid deviceId, string source, ILogger<StandardSpeechTranslation> logger)
{
    private const string Model = "qwen-mt-flash";
    private const int MaxSentenceChars = 4000;

    internal static readonly TimeSpan TranslationTimeout = TimeSpan.FromMilliseconds(1500);
    private static readonly TimeSpan FirstPreviewTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan SentenceSpacing = TimeSpan.FromMilliseconds(700);
    private static readonly TimeSpan PhraseSpacing = TimeSpan.FromMilliseconds(1400);
    private readonly HashSet<int> _finalIds = [];
    private readonly Dictionary<int, StandardSpeechSentence> _drafts = [];
    private enum Attempt { Preview, Final, Recovery }
    private readonly record struct Translation(string Text, bool Retryable = false);
    private sealed record Preview(StandardSpeechSentence Sentence, int Revision, string Phrase, Task<Translation> Result,
        CancellationTokenSource Lifetime, bool Cold);
    private sealed record Deferred(StandardSpeechSentence Line, string Previous, TimeSpan AudioSent);
    private Deferred? _deferred;
    private Preview? _preview;
    private bool _hasRequestedTranslation;
    private TimeSpan? _lastPreviewAudio;

    internal string Target { get; private set; } = "";
    internal StandardSpeechPause Pause { get; } = new();

    internal bool SelectTarget(string? code)
    {
        if (code is null || !LanguageCatalog.StandardSpeechTargets.ContainsKey(code)) return false;
        Target = code;
        return true;
    }

    internal async Task SendCaptionAsync(WebSocket client, int id, string text, bool final,
        TimeSpan audioSent, int pausedWord, CancellationToken ct)
    {
        // 上游可能重发终稿或回放旧草稿，不能重复翻译或覆盖已确认的字幕。
        if (id < 0 || string.IsNullOrWhiteSpace(text) || _finalIds.Contains(id)) return;
        if (!_drafts.TryGetValue(id, out var line))
            _drafts.Add(id, line = new StandardSpeechSentence(id, Target));
        var previous = line.Text;
        var end = line.Update(text, final, pausedWord);
        if (line.IsAligned)
            await line.SendAsync(client, false, ct).ConfigureAwait(false);

        if (!final)
        {
            // v269：请求在途时只留最新两帧的比较依据，不积压旧草稿。完成后重新计算未译部分。
            if (_preview is null) TryPreview(line, end, audioSent, ct);
            else _deferred = new(line, previous, audioSent);
            return;
        }

        // 等已发出的短句回执后再计算尾段，避免在同一终稿里重复翻译已确认的部分。
        _deferred = null; // 终稿直接补尾，不再派发待处理的草稿。
        _finalIds.Add(id);
        _drafts.Remove(id);
        // v263：终稿可能紧跟首个草稿到达。不能让冷启动余量挤占尾句的收尾时间。
        if (_preview is { Cold: true } cold) cold.Lifetime.CancelAfter(TranslationTimeout);
        await CompletePreviewAsync(client, ct).ConfigureAwait(false);
        line.TrimMismatchedSuffix();
        if (text.Length <= MaxSentenceChars && line.HasPendingText)
        {
            var tail = text[line.TranslatedThrough..].Trim();
            var result = await TranslateAsync(tail, Attempt.Final, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            // 只发一次终稿。已确认的译文不再请求，失败的尾段在独立任务中补齐。
            if (result.Retryable && TryRecover(line, tail, ct)) return;
            line.Append(text.Length, result.Text);
        }
        await line.SendAsync(client, true, ct).ConfigureAwait(false);
    }

    private async Task CompletePreviewAsync(WebSocket client, CancellationToken ct)
    {
        if (_preview is not { } pending) return;
        _preview = null;
        var deferred = _deferred;
        _deferred = null;
        await ApplyPreviewAsync(client, pending, ct).ConfigureAwait(false);
        if (deferred is null || ct.IsCancellationRequested) return;
        // 译文到达时切点可能已变，不能用请求前的下标重译。仍按收到草稿时已送出的音频限速。
        var line = deferred.Line;
        TryPreview(line, line.FindStableTail(deferred.Previous), deferred.AudioSent, ct);
    }

    private static async Task ApplyPreviewAsync(WebSocket client, Preview pending, CancellationToken ct)
    {
        using var lifetime = pending.Lifetime;
        var translation = (await pending.Result.ConfigureAwait(false)).Text;
        ct.ThrowIfCancellationRequested();
        var line = pending.Sentence;
        // v264：回包时可能已经删改过前段标点；按最新原文中的片段位置接续，不能沿用请求时的偏移。
        // 即使旧请求的文字恰好也是新片开头，也不能跨修订接回。
        if (!line.IsAligned || line.Revision != pending.Revision) return;
        var length = StandardSpeechBreaks.MatchBoundary(line.Text.AsSpan(line.TranslatedThrough), pending.Phrase);
        if (length <= 0) return;
        if (string.IsNullOrWhiteSpace(translation))
        {
            line.RejectPreview(pending.Phrase);
            return;
        }
        line.Append(line.TranslatedThrough + length, translation);
        await line.SendAsync(client, false, ct).ConfigureAwait(false);
    }

    private async Task CancelPreviewAsync()
    {
        if (_preview is not { } pending) return;
        _preview = null;
        using var lifetime = pending.Lifetime;
        _deferred = null;
        lifetime.Cancel();
        await pending.Result.ConfigureAwait(false);
    }

    private void TryPreview(StandardSpeechSentence line, int end, TimeSpan audioSent, CancellationToken ct)
    {
        if (!CanPreview(line, end, audioSent)) return;
        _lastPreviewAudio = audioSent;
        var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var part = line.Text[line.TranslatedThrough..end];
        var cold = !_hasRequestedTranslation;
        _preview = new Preview(line, line.Revision, part,
            TranslateAsync(part.Trim(), Attempt.Preview, lifetime.Token), lifetime, cold);
    }

    private bool CanPreview(StandardSpeechSentence line, int end, TimeSpan audioSent)
    {
        if (_preview is not null || end <= line.TranslatedThrough || line.Text.Length > MaxSentenceChars) return false;
        if (_lastPreviewAudio is not { } last) return true;

        // v265：新发言和完整句不必等上个短语的合并窗口。把所有逗号也加速会抢译插入语
        // 前的半句，增加改译次数；同一发言内的弱停顿和无标点兜底仍按原间隔合并。
        return audioSent - last >= (line.IsFastBoundary(end) ? SentenceSpacing : PhraseSpacing);
    }

    private async Task<Translation> TranslateAsync(string text, Attempt attempt, CancellationToken ct)
    {
        if (text.Length == 0 || text.Length > MaxSentenceChars) return new("");
        var isPreview = attempt == Attempt.Preview;
        // 只接受 ASR 返回的稳定前缀和终稿尾段，不接受客户端提交文本绕过独立的文本额度。
        var request = JsonSerializer.Serialize(new
        {
            model = Model,
            messages = new[] { new { role = "user", content = StandardSpeechBreaks.TranslationInput(text) } },
            translation_options = new { source_lang = "auto", target_lang = LanguageCatalog.ToApiName(Target) }
        });
        // v263：连接池冷启动可能用掉首条短译的大半预算。只给首次预览余量，不额外发预热请求。
        var first = !_hasRequestedTranslation;
        _hasRequestedTranslation = true;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var timeout = attempt == Attempt.Recovery ? RecoveryTimeout
            : first && isPreview ? FirstPreviewTimeout : TranslationTimeout;
        deadline.CancelAfter(timeout);
        using var content = new StandardSpeechContent(request);
        var response = await upstream.SendSpeechTranslationAsync(content, deadline.Token).ConfigureAwait(false);
        var result = response.Succeeded ? ReadTranslation(response.Body) : "";
        var hasTranslation = !string.IsNullOrWhiteSpace(result);
        if (first || !hasTranslation || attempt == Attempt.Recovery)
            content.LogTiming(logger, response.StatusCode, attempt.ToString(), ct.IsCancellationRequested,
                deadline.IsCancellationRequested, hasTranslation);
        bool retryable = !hasTranslation && !ct.IsCancellationRequested &&
            (response.Succeeded || response.StatusCode is 408 or 500 or 502 or 503 or 504);
        if (!response.Succeeded && !response.OutcomeUnknown) return new("", retryable);
        if (!DashScopeGateway.TryReadUsage(response.Body, out var input, out var output))
            input = text.Length;
        // ASR 每秒已扣会员字符。翻译成本照常计入网关估算，但不能重复扣会员余额。
        store.RecordUsage(userId, deviceId, 0, Model, (int)Math.Clamp(input, 0, int.MaxValue),
            (int)Math.Clamp(output, 0, int.MaxValue), Pricing.TextCostMicros(Model, input, output),
            database.NowUnix, source);
        return new(result, retryable);
    }

    private static string ReadTranslation(string body)
    {
        try
        {
            using var json = JsonDocument.Parse(body);
            if (json.RootElement.Field("choices") is { ValueKind: JsonValueKind.Array } choices
                && choices.GetArrayLength() > 0)
                return choices[0].Field("message").Field("content") is { ValueKind: JsonValueKind.String } content
                    ? content.GetString() ?? "" : "";
        }
        catch (JsonException)
        {
            // 没有可解析的译文时仍交付已识别的原文。
        }
        return "";
    }
}
