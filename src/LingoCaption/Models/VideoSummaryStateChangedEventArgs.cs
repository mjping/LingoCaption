namespace LingoCaption.Models;

public sealed class VideoSummaryStateChangedEventArgs(
    VideoSummaryWorkflowState state,
    string message,
    VideoSummaryResult? result = null) : EventArgs
{
    public VideoSummaryWorkflowState State { get; } = state;
    public string Message { get; } = message;
    public VideoSummaryResult? Result { get; } = result;
}
