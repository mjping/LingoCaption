namespace LingoCaption.Models;

public sealed record TimedSubtitleFrame(
    long Generation, string MediaId, string CueId, string PrimaryText, string SecondaryText,
    double Position, double Start, double End, bool IsTranslated,
    string[]? ReadyCueIds = null);
