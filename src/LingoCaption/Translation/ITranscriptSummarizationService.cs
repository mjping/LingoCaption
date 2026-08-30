using LingoCaption.Models;

namespace LingoCaption.Translation;

public interface ITranscriptSummarizationService
{
    Task<StructuredVideoSummary> SummarizeAsync(
        TranscriptDocument transcript,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default);
}
