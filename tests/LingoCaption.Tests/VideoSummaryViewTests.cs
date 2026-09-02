using LingoCaption.Models;

namespace LingoCaption.Tests;

public sealed class VideoSummaryViewTests
{
    [Fact]
    public void DefaultSamplingPreset_IsBalanced()
    {
        Assert.Equal(
            VideoFrameSamplingPreset.Balanced,
            VideoSummaryView.DefaultSamplingPreset);
    }

    [Theory]
    [InlineData("video.mp4")]
    [InlineData("video.MKV")]
    [InlineData("video.webm")]
    [InlineData("video.mov")]
    [InlineData("video.avi")]
    [InlineData("video.wmv")]
    [InlineData("video.flv")]
    [InlineData("video.mpeg")]
    [InlineData("video.mpg")]
    [InlineData("video.m4v")]
    public void IsSupportedVideoExtension_AcceptsSupportedFormats(string path)
    {
        Assert.True(VideoSummaryView.IsSupportedVideoExtension(path));
    }

    [Theory]
    [InlineData("audio.mp3")]
    [InlineData("document.txt")]
    [InlineData("no-extension")]
    public void IsSupportedVideoExtension_RejectsOtherFiles(string path)
    {
        Assert.False(VideoSummaryView.IsSupportedVideoExtension(path));
    }
}
