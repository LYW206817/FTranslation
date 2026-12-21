using FastTranslation.Core.Speech;

namespace FastTranslation.Server.Domain;

/// <summary>按开场时的有效档位报价，购买时间、订单来源和续费次数不参与计费。</summary>
internal static class SpeechTerms
{
    internal const int MemberLiveCharsPerSecond = 150;

    internal static bool CanDisplay(HttpRequest request) =>
        request.Headers[SpeechTermsProtocol.Header] == SpeechTermsProtocol.HeaderValue;

    // v260：免费和到期账号仍按基础费率；页面预估和握手必须用同一个报价。
    internal static int LiveRate(PlanTier effectiveTier, int baseRate) =>
        effectiveTier == PlanTier.Free ? baseRate : MemberLiveCharsPerSecond;
}
