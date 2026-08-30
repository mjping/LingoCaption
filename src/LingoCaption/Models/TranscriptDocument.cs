namespace LingoCaption.Models;

/// <summary>视频元数据与按时间排序的完整转写。</summary>
public sealed record TranscriptDocument(
    VideoMediaInfo Media,
    IReadOnlyList<TranscriptSegment> Segments);
