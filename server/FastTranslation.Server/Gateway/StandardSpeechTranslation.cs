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

internal sealed class StandardSpeechTranslation(DashScopeGateway upstream, AccountStore store, ServerDatabase database,
    Guid userId, Guid deviceId, string source, ILogger<StandardSpeechTranslation> logger)
{
    private const string Model = "qwen-mt-flash";
    private const int MaxSentenceChars = 4000;

    internal static readonly TimeSpan TranslationTimeout = TimeSpan.FromMilliseconds(1500);
    private static readonly TimeSpan FirstPreviewTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan SentenceSpacing = TimeSpan.FromMilliseconds(1200);
    private static readonly TimeSpan PhraseSpacing = TimeSpan.FromMilliseconds(2500);
    private readonly HashSet<int> _finalIds = [];
    private readonly Dictionary<int, StandardSpeechSentence> _drafts = [];
    private sealed record Preview(StandardSpeechSentence Sentence, string Phrase, Task<string> Result,
        CancellationTokenSource Lifetime);
    private Preview? _preview;
    private bool _hasRequestedTranslation;
    private TimeSpan? _lastPreviewAudio;

    internal Task? Pending => _preview?.Result;
    internal string Target { get; private set; } = "";

    internal bool SelectTarget(string? code)
    {
        if (code is null || !LanguageCatalog.StandardSpeechTargets.ContainsKey(code)) return false;
        Target = code;
        return true;
    }

    internal async Task SendCaptionAsync(WebSocket client, int id, string text, bool final,
        TimeSpan audioSent, CancellationToken ct)
    {
        // 上游可能重发终稿或回放旧草稿，不能重复翻译或覆盖已确认的字幕。
        if (id < 0 || string.IsNullOrWhiteSpace(text) || _finalIds.Contains(id)) return;
        if (!_drafts.TryGetValue(id, out var line))
            _drafts.Add(id, line = new StandardSpeechSentence(id, Target));
        var end = line.Update(text, final);
        if (line.IsAligned)
            await line.SendAsync(client, false, ct).ConfigureAwait(false);

        if (!final)
        {
            // v262：每个语音会话至多一个短句翻译在途。只观察最新草稿，不为每次识别改字堆积请求。
            // 连续逗号也可能在不到一秒内触发多次短译。按实际送出的音频合并过密的短句，
            // 不延迟终稿，不计入结算时长，暂停和网络卡顿也不积攒可突发的请求。
            if (CanPreview(line, end, audioSent))
            {
                _lastPreviewAudio = audioSent;
                var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var part = text[line.TranslatedThrough..end];
                _preview = new Preview(line, part, TranslateAsync(part.Trim(), true, lifetime.Token), lifetime);
            }
            return;
        }

        // 等已发出的短句回执后再计算尾段，避免在同一终稿里重复翻译已确认的部分。
        _finalIds.Add(id);
        _drafts.Remove(id);
        // v263：终稿可能紧跟首个草稿到达。不能让冷启动余量挤占尾句的收尾时间。
        _preview?.Lifetime.CancelAfter(TranslationTimeout);
        await CompletePreviewAsync(client, ct).ConfigureAwait(false);
        line.ReconcileFinal();
        if (text.Length <= MaxSentenceChars && line.HasPendingText)
        {
            var tail = text[line.TranslatedThrough..].Trim();
            line.Append(text.Length, await TranslateAsync(tail, false, ct).ConfigureAwait(false));
        }
        await line.SendAsync(client, true, ct).ConfigureAwait(false);
    }

    internal async Task CompletePreviewAsync(WebSocket client, CancellationToken ct)
    {
        if (_preview is not { } pending) return;
        _preview = null;
        using var lifetime = pending.Lifetime;
        var translation = await pending.Result.ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        var line = pending.Sentence;
        // v264：回包时可能已经删改过前段标点；按最新原文中的片段位置接续，不能沿用请求时的偏移。
        if (!line.IsAligned) return;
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

    internal async Task CancelPreviewAsync()
    {
        if (_preview is not { } pending) return;
        _preview = null;
        using var lifetime = pending.Lifetime;
        lifetime.Cancel();
        await pending.Result.ConfigureAwait(false);
    }

    private bool CanPreview(StandardSpeechSentence line, int end, TimeSpan audioSent)
    {
        if (_preview is not null || end <= line.TranslatedThrough || line.Text.Length > MaxSentenceChars) return false;
        if (_lastPreviewAudio is not { } last) return true;

        // v265：新发言和完整句不必等上个短语的合并窗口。把所有逗号也加速会抢译插入语
        // 前的半句，增加改译次数；同一发言内的弱停顿和无标点兜底仍按原间隔合并。
        var fast = line.TranslatedThrough == 0
            || StandardSpeechBreaks.IsSentenceBoundary(line.Text[end - 1], line.Text.AsSpan(end));
        return audioSent - last >= (fast ? SentenceSpacing : PhraseSpacing);
    }

    private async Task<string> TranslateAsync(string text, bool isPreview, CancellationToken ct)
    {
        if (text.Length == 0 || text.Length > MaxSentenceChars) return "";
        // 只接受 ASR 返回的稳定前缀和终稿尾段，不接受客户端提交文本绕过独立的文本额度。
        var request = JsonSerializer.Serialize(new
        {
            model = Model,
            messages = new[] { new { role = "user", content = text } },
            translation_options = new { source_lang = "auto", target_lang = LanguageCatalog.ToApiName(Target) }
        });
        // v263：连接池冷启动可能用掉首条短译的大半预算。只给首次预览余量，不额外发预热请求。
        var first = !_hasRequestedTranslation;
        _hasRequestedTranslation = true;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(first && isPreview ? FirstPreviewTimeout : TranslationTimeout);
        using var content = new StandardSpeechContent(request);
        var response = await upstream.SendSpeechTranslationAsync(content, deadline.Token).ConfigureAwait(false);
        var result = response.Succeeded ? ReadTranslation(response.Body) : "";
        var hasTranslation = !string.IsNullOrWhiteSpace(result);
        if (first || !hasTranslation)
            content.LogTiming(logger, response.StatusCode, isPreview, deadline.IsCancellationRequested, hasTranslation);
        if (!response.Succeeded && !response.OutcomeUnknown) return "";
        if (!DashScopeGateway.TryReadUsage(response.Body, out var input, out var output))
            input = text.Length;
        // ASR 每秒已扣会员字符。翻译成本照常计入网关估算，但不能重复扣会员余额。
        store.RecordUsage(userId, deviceId, 0, Model, (int)Math.Clamp(input, 0, int.MaxValue),
            (int)Math.Clamp(output, 0, int.MaxValue), Pricing.TextCostMicros(Model, input, output),
            database.NowUnix, source);
        return result;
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
