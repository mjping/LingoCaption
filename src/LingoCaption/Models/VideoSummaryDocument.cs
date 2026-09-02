namespace LingoCaption.Models;

/// <summary>多模态视频总结所需的媒体信息、语音转写和关键帧。</summary>
public sealed record VideoSummaryDocument(
    VideoMediaInfo Media,
    IReadOnlyList<TranscriptSegment> Segments,
    IReadOnlyList<VideoFrame> Frames);
