namespace LingoCaption.Models;

/// <summary>可验证并导出为 Markdown 的结构化视频总结。</summary>
public sealed record StructuredVideoSummary(
    string Title,
    string Overview,
    IReadOnlyList<string> KeyPoints,
    IReadOnlyList<SummaryTimelineSection> Timeline,
    string Conclusion);
