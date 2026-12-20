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
    Guid userId, Guid deviceId, string source)
{
    private const string Model = "qwen-mt-flash";
    private const int MaxSentenceChars = 4000;

    private static readonly TimeSpan TranslationTimeout = TimeSpan.FromMilliseconds(1500);
    private readonly HashSet<int> _finalIds = [];
    internal string Target { get; private set; } = "";

    internal bool SelectTarget(string? code)
    {
        if (code is null || !LanguageCatalog.StandardSpeechTargets.ContainsKey(code)) return false;
        Target = code;
        return true;
    }

    internal async Task SendCaptionAsync(WebSocket client, int id, string text, bool final, CancellationToken ct)
    {
        // 同一识别连接按顺序处理。上游可能重发终稿或回放旧草稿，不能重复翻译或覆盖已确认的字幕。
        if (id < 0 || string.IsNullOrWhiteSpace(text) || _finalIds.Contains(id)) return;
        Task SendAsync(string target, bool done) => DashScopeSpeechGateway.SendTextAsync(client,
            JsonSerializer.Serialize(new { type = "caption", id, text, target, final = done }), ct);

        await SendAsync("", false).ConfigureAwait(false);
        if (!final) return;
        _finalIds.Add(id);
        var translated = await TranslateAsync(text, ct).ConfigureAwait(false);
        await SendAsync(translated, true).ConfigureAwait(false);
    }

    private async Task<string> TranslateAsync(string text, CancellationToken ct)
    {
        if (text.Length == 0 || text.Length > MaxSentenceChars) return "";
        // 只能翻译 ASR 上游输出的终稿，不接受客户端提交文本绕过独立的文本额度。
        var request = JsonSerializer.Serialize(new
        {
            model = Model,
            messages = new[] { new { role = "user", content = text } },
            translation_options = new { source_lang = "auto", target_lang = LanguageCatalog.ToApiName(Target) }
        });
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TranslationTimeout);
        var response = await upstream.SendSpeechTranslationAsync(request, deadline.Token).ConfigureAwait(false);
        if (!response.Succeeded && !response.OutcomeUnknown) return "";
        if (!DashScopeGateway.TryReadUsage(response.Body, out var input, out var output))
            input = text.Length;
        // ASR 每秒已扣会员字符。翻译成本照常计入网关估算，但不能重复扣会员余额。
        store.RecordUsage(userId, deviceId, 0, Model, (int)Math.Clamp(input, 0, int.MaxValue),
            (int)Math.Clamp(output, 0, int.MaxValue), Pricing.TextCostMicros(Model, input, output),
            database.NowUnix, source);
        if (!response.Succeeded) return "";
        try
        {
            using var json = JsonDocument.Parse(response.Body);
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
