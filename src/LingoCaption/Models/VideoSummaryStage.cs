namespace LingoCaption.Models;

public enum VideoSummaryStage
{
    Validating,
    ExtractingAudio,
    Uploading,
    Transcribing,
    Summarizing,
    Writing
}
