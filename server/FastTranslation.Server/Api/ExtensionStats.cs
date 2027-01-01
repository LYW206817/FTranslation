namespace FastTranslation.Server.Api;

internal sealed record ExtensionEvent(Guid EventId, string Feature, string Provider, string Result,
    int DurationMs, string Version);
