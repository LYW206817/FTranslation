namespace FastTranslation.Server.Gateway;

/// <summary>
/// 日预算桶的名字。桶名同时是 <c>usage_events.source</c>：预留、结算、当日已花费、
/// 管理页与监控告警五处必须用同一个字符串，否则某处会悄悄看到 0 成本而永不告警。
/// </summary>
public static class GatewayBuckets
{
    /// <summary>免费账号（含订阅已到期）的文本 / 图片 / OCR。</summary>
    public const string Free = "gateway";

    /// <summary>有效会员非语音成本只做统计，仍按原来源保留待核对和已结算金额。</summary>
    public const string Paid = "gateway_paid";

    /// <summary>免费语音独立熔断，不占免费文本或会员预算。</summary>
    public const string FreeSpeech = "speech_free";

    /// <summary>会员语音成本只做统计，不设共享日闸门；历史混合来源 speech 不回填。</summary>
    public const string PaidSpeech = "speech_paid";

    /// <summary>会员按月使用，外部监控的告警阈值不应被网关当作准入条件。</summary>
    internal static (string Source, long BudgetMicros) ForTranslation(bool isFree, GatewayOptions options) =>
        isFree ? (Free, options.DailyBudgetMicros) : (Paid, 0L);

    /// <summary>按管理页顺序返回来源和实际日预算；预算 0 表示不限。</summary>
    public static IReadOnlyList<(string Source, long BudgetMicros)> All(GatewayOptions options) =>
    [
        ForTranslation(true, options),
        ForTranslation(false, options),
        (FreeSpeech, options.Speech.DailyBudgetMicros),
    ];
}
