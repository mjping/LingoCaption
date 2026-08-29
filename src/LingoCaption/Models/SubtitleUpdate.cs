namespace LingoCaption.Models;

/// <summary>一次主字幕与可选辅助字幕的局部或最终快照。</summary>
public sealed record SubtitleUpdate(
    string PrimaryText,
    string SecondaryText,
    bool IsFinal,
    DateTimeOffset ReceivedAt);
