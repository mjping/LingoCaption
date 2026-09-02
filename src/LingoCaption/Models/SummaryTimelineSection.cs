namespace LingoCaption.Models;

/// <summary>总结报告中的一个带时间范围章节。</summary>
public sealed record SummaryTimelineSection(
    TimeSpan Start,
    TimeSpan End,
    string Heading,
    string Summary,
    string RepresentativeFrameId);
