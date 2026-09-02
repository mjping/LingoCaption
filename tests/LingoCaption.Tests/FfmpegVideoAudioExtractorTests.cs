using LingoCaption.Media;

namespace LingoCaption.Tests;

public sealed class FfmpegVideoAudioExtractorTests
{
    [Fact]
    public void ProbeResult_SelectsDefaultAudioStreamAndReadsMetadata()
    {
        const string json = """
            {
              "streams": [
                {"index":0,"codec_type":"video","disposition":{"default":1}},
                {"index":1,"codec_type":"audio","disposition":{"default":0}},
                {"index":2,"codec_type":"audio","disposition":{"default":1}}
              ],
              "format": {
                "format_name":"matroska,webm",
                "duration":"125.500000",
                "size":"123456"
              }
            }
            """;

        var media = FfmpegVideoAudioExtractor.ParseProbeResult(json, "示例 视频.mkv");

        Assert.Equal("示例 视频.mkv", media.FileName);
        Assert.Equal("matroska,webm", media.ContainerFormat);
        Assert.Equal(TimeSpan.FromSeconds(125.5), media.Duration);
        Assert.Equal(123456, media.FileSizeBytes);
        Assert.Equal(0, media.VideoStreamIndex);
        Assert.Equal(2, media.AudioStreamIndex);
    }

    [Fact]
    public void ProbeResult_AcceptsVideoWithoutAudio()
    {
        const string json = """
            {
              "streams": [{"index":0,"codec_type":"video","disposition":{"default":1}}],
              "format":{"format_name":"mov,mp4","duration":"60","size":"1000"}
            }
            """;

        var media = FfmpegVideoAudioExtractor.ParseProbeResult(json, "silent.mp4");

        Assert.Equal(0, media.VideoStreamIndex);
        Assert.Null(media.AudioStreamIndex);
    }

    [Fact]
    public void ProbeResult_UsesFirstAudioStreamWhenNoneIsDefault()
    {
        const string json = """
            {
              "streams": [
                {"index":0,"codec_type":"video","disposition":{"default":1}},
                {"index":3,"codec_type":"audio","disposition":{"default":0}},
                {"index":4,"codec_type":"audio","disposition":{"default":0}}
              ],
              "format":{"format_name":"matroska,webm","duration":"60","size":"1000"}
            }
            """;

        var media = FfmpegVideoAudioExtractor.ParseProbeResult(json, "多音轨.mkv");

        Assert.Equal(0, media.VideoStreamIndex);
        Assert.Equal(3, media.AudioStreamIndex);
    }

    [Fact]
    public void ProbeResult_RejectsFileWithoutVideoStream()
    {
        const string json = """
            {
              "streams": [{"index":1,"codec_type":"audio","disposition":{"default":1}}],
              "format":{"format_name":"mov,mp4","duration":"60","size":"1000"}
            }
            """;

        var error = Assert.Throws<InvalidOperationException>(
            () => FfmpegVideoAudioExtractor.ParseProbeResult(json, "audio-only.mp4"));

        Assert.Contains("视频画面", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ProbeResult_RejectsVideoLongerThanTwelveHours()
    {
        const string json = """
            {
              "streams": [{"index":1,"codec_type":"audio","disposition":{"default":1}}],
              "format":{"format_name":"mov,mp4","duration":"43200.001","size":"1000"}
            }
            """;

        var error = Assert.Throws<InvalidOperationException>(
            () => FfmpegVideoAudioExtractor.ParseProbeResult(json, "too-long.mp4"));

        Assert.Contains("12 小时", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Progress_UsesMicrosecondsAndClampsToDuration()
    {
        Assert.True(FfmpegVideoAudioExtractor.TryReadProgress(
            "out_time_us=5000000",
            TimeSpan.FromSeconds(10),
            out var half));
        Assert.Equal(0.5, half);

        Assert.True(FfmpegVideoAudioExtractor.TryReadProgress(
            "progress=end",
            TimeSpan.FromSeconds(10),
            out var completed));
        Assert.Equal(1, completed);
    }
}
