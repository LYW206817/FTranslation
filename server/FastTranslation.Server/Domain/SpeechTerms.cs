using FastTranslation.Core.Speech;

namespace FastTranslation.Server.Domain;

/// <summary>已有权益固定走旧费率；只有确认了新条款的首购才进入新费率。</summary>
internal static class SpeechTerms
{
    internal const int NeverSubscribed = 0;
    internal const int Legacy = 1;
    internal const int Revised = 2;
    internal const int RevisedLiveCharsPerSecond = 150;

    internal static bool CanDisplay(HttpRequest request) =>
        request.Headers[SpeechTermsProtocol.Header] == SpeechTermsProtocol.HeaderValue;

    internal static int Rate(int terms, PlanTier effectiveTier, int legacyRate) =>
        terms == Revised && effectiveTier != PlanTier.Free ? RevisedLiveCharsPerSecond : legacyRate;
}
