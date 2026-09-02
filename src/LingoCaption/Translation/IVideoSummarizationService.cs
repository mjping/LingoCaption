using LingoCaption.Models;

namespace LingoCaption.Translation;

public interface IVideoSummarizationService
{
    Task<StructuredVideoSummary> SummarizeAsync(
        VideoSummaryDocument document,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default);
}
