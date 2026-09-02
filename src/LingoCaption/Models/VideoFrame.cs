namespace LingoCaption.Models;

/// <summary>本地提取并带有视频时间戳的分析帧。</summary>
public sealed record VideoFrame(
    string Id,
    TimeSpan Timestamp,
    string FilePath);
