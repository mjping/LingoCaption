namespace LingoCaption.Models;

/// <summary>视频总结任务当前阶段及可选的真实完成比例。</summary>
public sealed record VideoSummaryProgress(
    VideoSummaryStage Stage,
    string Message,
    double? Fraction = null);
