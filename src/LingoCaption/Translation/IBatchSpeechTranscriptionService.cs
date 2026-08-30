using LingoCaption.Models;

namespace LingoCaption.Translation;

public interface IBatchSpeechTranscriptionService
{
    Task<IReadOnlyList<TranscriptSegment>> TranscribeAsync(
        string audioPath,
        IProgress<double?>? progress = null,
        CancellationToken cancellationToken = default);
}
