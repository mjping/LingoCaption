namespace LingoCaption.Models;

public sealed record BrowserSessionDiagnostics(
    bool UsingBrowser, string Source, string Title, string Track, string Reason,
    int TranslationRequests, int CacheHits, int DisplayedCues, int OnTimeCues,
    double? FirstTranslationMilliseconds);
