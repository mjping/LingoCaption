using LingoCaption.Models;

namespace LingoCaption.Media;

public interface IVideoFrameExtractor
{
    Task<IReadOnlyList<VideoFrame>> ExtractFramesAsync(
        string inputPath,
        VideoMediaInfo media,
        string outputDirectory,
        VideoFrameSamplingPreset preset,
        IProgress<VideoFrameExtractionProgress>? progress = null,
        CancellationToken cancellationToken = default);
}
