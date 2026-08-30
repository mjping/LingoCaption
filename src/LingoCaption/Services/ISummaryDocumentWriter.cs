using LingoCaption.Models;

namespace LingoCaption.Services;

public interface ISummaryDocumentWriter
{
    Task WriteAsync(
        string outputPath,
        VideoMediaInfo media,
        StructuredVideoSummary summary,
        CancellationToken cancellationToken = default);
}
