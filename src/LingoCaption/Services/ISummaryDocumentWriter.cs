using LingoCaption.Models;

namespace LingoCaption.Services;

public interface ISummaryDocumentWriter
{
    Task<int> WriteAsync(
        string outputPath,
        VideoSummaryDocument document,
        StructuredVideoSummary summary,
        CancellationToken cancellationToken = default);
}
