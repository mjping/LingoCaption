namespace LingoCaption.Models;

/// <summary>某个语音段的主字幕与可选辅助字幕局部或最终快照。</summary>
public sealed record SubtitleUpdate(
    string PrimaryText,
    string SecondaryText,
    bool IsFinal,
    DateTimeOffset ReceivedAt,
    string SegmentId,
    long SegmentSequence,
    TimeSpan? SpeechDuration = null,
    int? PrimaryStableTextLength = null,
    int? SecondaryStableTextLength = null,
    int? PrimaryPredictedStableTextLength = null,
    int? SecondaryPredictedStableTextLength = null,
    bool SpeechStopped = false);
