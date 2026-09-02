namespace LingoCaption.Models;

/// <summary>单次本地视频总结任务的输入和输出位置。</summary>
public sealed record VideoSummaryRequest(
    string InputPath,
    string OutputPath,
    VideoFrameSamplingPreset SamplingPreset = VideoFrameSamplingPreset.Balanced);
