namespace LingoCaption.Models;

/// <summary>一次原文与译文的局部或最终快照。</summary>
public sealed record SubtitleUpdate(
    string SourceText,
    string TranslatedText,
    bool IsFinal,
    DateTimeOffset ReceivedAt);
