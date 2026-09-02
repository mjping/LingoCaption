namespace LingoCaption.Models;

/// <summary>成功完成的视频总结任务结果。</summary>
public sealed record VideoSummaryResult(
    string OutputPath,
    VideoMediaInfo Media,
    StructuredVideoSummary Summary,
    int TranscriptSegmentCount,
    int AnalyzedFrameCount,
    int EmbeddedFrameCount);
