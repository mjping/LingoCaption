namespace LingoCaption.Models;

public enum VideoSummaryStage
{
    Validating,
    ExtractingAudio,
    ExtractingFrames,
    Uploading,
    Transcribing,
    Analyzing,
    Summarizing,
    Writing
}
