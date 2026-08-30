using LingoCaption.Models;

namespace LingoCaption.Media;

public interface IVideoAudioExtractor
{
    Task<VideoMediaInfo> ProbeAsync(
        string inputPath,
        CancellationToken cancellationToken = default);

    Task ExtractAudioAsync(
        string inputPath,
        VideoMediaInfo media,
        string outputPath,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default);
}
