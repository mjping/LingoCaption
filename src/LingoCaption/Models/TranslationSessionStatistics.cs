namespace LingoCaption.Models;

/// <summary>当前实时会话中可直接观测的完整性、响应延迟和音频传输指标。</summary>
public sealed record TranslationSessionStatistics(
    int DetectedSegmentCount,
    int CompletedSegmentCount,
    int FailedSegmentCount,
    int ProviderErrorCount,
    long SubmittedAudioBytes,
    long DroppedAudioBytes,
    int DroppedAudioFrameCount,
    long SuppressedSilentAudioBytes,
    int SuppressedSilentAudioFrameCount,
    int VadSilenceDurationMilliseconds,
    double? AverageFirstResultLatencyMilliseconds,
    double? AverageFinalResultLatencyMilliseconds)
{
    private const double PcmBytesPerSecond = 16_000 * 2;

    public static TranslationSessionStatistics Empty { get; } = new(
        0,
        0,
        0,
        0,
        0,
        0,
        0,
        0,
        0,
        0,
        null,
        null);

    /// <summary>服务端正常完成的片段占已检测片段比例；不代表文字内容准确率。</summary>
    public double? ResultCompletionRate => DetectedSegmentCount == 0
        ? null
        : (double)CompletedSegmentCount / DetectedSegmentCount;

    public double AudioDropRate => SubmittedAudioBytes == 0
        ? 0
        : (double)DroppedAudioBytes / SubmittedAudioBytes;

    public TimeSpan DroppedAudioDuration => TimeSpan.FromSeconds(
        DroppedAudioBytes / PcmBytesPerSecond);

    public TimeSpan SuppressedSilentAudioDuration => TimeSpan.FromSeconds(
        SuppressedSilentAudioBytes / PcmBytesPerSecond);
}
