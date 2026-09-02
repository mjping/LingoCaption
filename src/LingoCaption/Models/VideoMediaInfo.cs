namespace LingoCaption.Models;

/// <summary>经媒体探测确认的视频流和可选默认音轨信息。</summary>
public sealed record VideoMediaInfo(
    string FileName,
    string ContainerFormat,
    TimeSpan Duration,
    long FileSizeBytes,
    int VideoStreamIndex,
    int? AudioStreamIndex);
