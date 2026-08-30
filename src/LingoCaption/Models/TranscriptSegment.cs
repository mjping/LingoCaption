namespace LingoCaption.Models;

/// <summary>带视频时间轴位置的最终语音转写片段。</summary>
public sealed record TranscriptSegment(
    TimeSpan Start,
    TimeSpan End,
    string Language,
    string Text);
