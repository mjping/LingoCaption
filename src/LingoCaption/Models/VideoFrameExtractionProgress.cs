namespace LingoCaption.Models;

/// <summary>关键帧提取的当前阶段、计数和可选完成比例。</summary>
public sealed record VideoFrameExtractionProgress(
    VideoFrameExtractionStage Stage,
    int? CandidateCount = null,
    int? PlannedFrameCount = null,
    int CompletedFrameCount = 0,
    double? Fraction = null);
