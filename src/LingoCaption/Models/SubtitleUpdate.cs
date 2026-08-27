namespace LingoCaption.Models;

public sealed record SubtitleUpdate(
    string SourceText,
    string TranslatedText,
    bool IsFinal,
    DateTimeOffset ReceivedAt);
