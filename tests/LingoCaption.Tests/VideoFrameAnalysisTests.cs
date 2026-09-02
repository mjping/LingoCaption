using LingoCaption.Media;

namespace LingoCaption.Tests;

public sealed class VideoFrameAnalysisTests
{
    private const int ScanWidth = 160;
    private const int ScanHeight = 90;

    [Fact]
    public void ComputeChange_ReturnsNormalizedGlobalAndRegionalDifferences()
    {
        var previous = new byte[ScanWidth * ScanHeight];
        var current = new byte[previous.Length];
        FillRegion(current, regionX: 3, regionY: 2, value: 255);

        var metrics = VideoFrameAnalysis.ComputeChange(
            previous,
            current,
            ScanWidth,
            ScanHeight);

        Assert.Equal(1d / 40d, metrics.GlobalDifference, precision: 10);
        Assert.Equal(0.5d, metrics.LocalDifference, precision: 10);
    }

    [Fact]
    public void ComputeChange_ReturnsOneForCompletelyDifferentFrames()
    {
        var black = new byte[ScanWidth * ScanHeight];
        var white = Enumerable.Repeat((byte)255, black.Length).ToArray();

        var metrics = VideoFrameAnalysis.ComputeChange(
            black,
            white,
            ScanWidth,
            ScanHeight);

        Assert.Equal(1, metrics.GlobalDifference);
        Assert.Equal(1, metrics.LocalDifference);
    }

    [Fact]
    public void ComputeRobustThreshold_UsesMedianAndMedianAbsoluteDeviation()
    {
        var threshold = VideoFrameAnalysis.ComputeRobustThreshold(
            [1d, 2d, 3d, 4d, 100d],
            floor: 0.5,
            factor: 2);

        Assert.Equal(3d + 2d * 1.4826d, threshold, precision: 10);
    }

    [Fact]
    public void ComputeRobustThreshold_UsesFloorForEmptyValuesAndZeroMad()
    {
        Assert.Equal(0.04, VideoFrameAnalysis.ComputeRobustThreshold([], 0.04, 3));
        Assert.Equal(
            0.2,
            VideoFrameAnalysis.ComputeRobustThreshold([0.1, 0.1, 0.1], 0.2, 3));
        Assert.Equal(
            0.3,
            VideoFrameAnalysis.ComputeRobustThreshold([0.3, 0.3, 0.3], 0.2, 3));
    }

    [Fact]
    public void AnalyzeQuality_DetectsDarkAndLowContrastBrightBlankFrames()
    {
        var black = new byte[ScanWidth * ScanHeight];
        var white = Enumerable.Repeat((byte)255, black.Length).ToArray();

        var blackMetrics = VideoFrameAnalysis.AnalyzeQuality(
            black,
            ScanWidth,
            ScanHeight);
        var whiteMetrics = VideoFrameAnalysis.AnalyzeQuality(
            white,
            ScanWidth,
            ScanHeight);

        Assert.Equal(0, blackMetrics.Sharpness);
        Assert.Equal(0, blackMetrics.MeanBrightness);
        Assert.Equal(1, blackMetrics.DarkPixelRatio);
        Assert.True(blackMetrics.IsBlank);
        Assert.Equal(255, whiteMetrics.MeanBrightness);
        Assert.Equal(0, whiteMetrics.Contrast);
        Assert.Equal(1, whiteMetrics.BrightPixelRatio);
        Assert.True(whiteMetrics.IsBlank);
    }

    [Fact]
    public void AnalyzeQuality_DoesNotRejectHighContrastFrameWithBrightMajority()
    {
        var frame = Enumerable.Repeat((byte)255, ScanWidth * ScanHeight).ToArray();
        Array.Fill(frame, (byte)0, 0, frame.Length * 14 / 100);

        var metrics = VideoFrameAnalysis.AnalyzeQuality(frame, ScanWidth, ScanHeight);

        Assert.True(metrics.BrightPixelRatio > 0.85);
        Assert.True(metrics.Contrast > 8);
        Assert.False(metrics.IsBlank);
    }

    [Fact]
    public void AnalyzeQuality_UsesStrictEightyFivePercentBlankBoundary()
    {
        var frame = Enumerable.Repeat((byte)128, ScanWidth * ScanHeight).ToArray();
        Array.Fill(frame, (byte)15, 0, frame.Length * 85 / 100);

        var boundaryMetrics = VideoFrameAnalysis.AnalyzeQuality(
            frame,
            ScanWidth,
            ScanHeight);
        frame[frame.Length * 85 / 100] = 15;
        var overBoundaryMetrics = VideoFrameAnalysis.AnalyzeQuality(
            frame,
            ScanWidth,
            ScanHeight);

        Assert.False(boundaryMetrics.IsBlank);
        Assert.True(overBoundaryMetrics.IsBlank);
    }

    [Fact]
    public void AnalyzeQuality_UsesStrictDarkAndBrightPixelValueBoundaries()
    {
        var darkBoundary = Enumerable.Repeat(
            (byte)16,
            ScanWidth * ScanHeight).ToArray();
        var belowDarkBoundary = Enumerable.Repeat(
            (byte)15,
            ScanWidth * ScanHeight).ToArray();
        var brightBoundary = Enumerable.Repeat(
            (byte)240,
            ScanWidth * ScanHeight).ToArray();
        var aboveBrightBoundary = Enumerable.Repeat(
            (byte)241,
            ScanWidth * ScanHeight).ToArray();

        var darkBoundaryMetrics = VideoFrameAnalysis.AnalyzeQuality(
            darkBoundary,
            ScanWidth,
            ScanHeight);
        var belowDarkBoundaryMetrics = VideoFrameAnalysis.AnalyzeQuality(
            belowDarkBoundary,
            ScanWidth,
            ScanHeight);
        var brightBoundaryMetrics = VideoFrameAnalysis.AnalyzeQuality(
            brightBoundary,
            ScanWidth,
            ScanHeight);
        var aboveBrightBoundaryMetrics = VideoFrameAnalysis.AnalyzeQuality(
            aboveBrightBoundary,
            ScanWidth,
            ScanHeight);

        Assert.Equal(0, darkBoundaryMetrics.DarkPixelRatio);
        Assert.False(darkBoundaryMetrics.IsBlank);
        Assert.Equal(1, belowDarkBoundaryMetrics.DarkPixelRatio);
        Assert.True(belowDarkBoundaryMetrics.IsBlank);
        Assert.Equal(0, brightBoundaryMetrics.BrightPixelRatio);
        Assert.False(brightBoundaryMetrics.IsBlank);
        Assert.Equal(1, aboveBrightBoundaryMetrics.BrightPixelRatio);
        Assert.True(aboveBrightBoundaryMetrics.IsBlank);
    }

    [Fact]
    public void AnalyzeQuality_AssignsMoreSharpnessToCheckerboardThanUniformFrame()
    {
        var uniform = Enumerable.Repeat((byte)128, ScanWidth * ScanHeight).ToArray();
        var checkerboard = new byte[uniform.Length];
        for (var y = 0; y < ScanHeight; y++)
        {
            for (var x = 0; x < ScanWidth; x++)
            {
                checkerboard[y * ScanWidth + x] = (byte)((x + y) % 2 == 0 ? 0 : 255);
            }
        }

        var uniformMetrics = VideoFrameAnalysis.AnalyzeQuality(
            uniform,
            ScanWidth,
            ScanHeight);
        var checkerboardMetrics = VideoFrameAnalysis.AnalyzeQuality(
            checkerboard,
            ScanWidth,
            ScanHeight);

        Assert.Equal(0, uniformMetrics.Sharpness);
        Assert.Equal(16, checkerboardMetrics.Sharpness, precision: 10);
    }

    [Fact]
    public void PerceptualHash_IsStableAndDistinguishesOppositeGradients()
    {
        var ascending = CreateHorizontalGradient(reverse: false);
        var descending = CreateHorizontalGradient(reverse: true);

        var firstHash = VideoFrameAnalysis.ComputePerceptualHash(
            ascending,
            ScanWidth,
            ScanHeight);
        var repeatedHash = VideoFrameAnalysis.ComputePerceptualHash(
            ascending,
            ScanWidth,
            ScanHeight);
        var oppositeHash = VideoFrameAnalysis.ComputePerceptualHash(
            descending,
            ScanWidth,
            ScanHeight);

        Assert.Equal(firstHash, repeatedHash);
        Assert.Equal(0, VideoFrameAnalysis.HammingDistance(firstHash, repeatedHash));
        Assert.Equal(64, VideoFrameAnalysis.HammingDistance(firstHash, oppositeHash));
    }

    [Fact]
    public void AnalysisMethods_RejectUnsupportedDimensionsAndIncorrectLengths()
    {
        var valid = new byte[ScanWidth * ScanHeight];

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            VideoFrameAnalysis.AnalyzeQuality(valid, 90, 160));
        Assert.Throws<ArgumentException>(() =>
            VideoFrameAnalysis.ComputePerceptualHash(valid[..^1], ScanWidth, ScanHeight));
        Assert.Throws<ArgumentException>(() =>
            VideoFrameAnalysis.ComputeChange(
                valid,
                valid[..^1],
                ScanWidth,
                ScanHeight));
    }

    [Fact]
    public void AnalysisMethods_AcceptRefinementFrameDimensions()
    {
        const int width = 320;
        const int height = 180;
        var frame = Enumerable.Repeat((byte)128, width * height).ToArray();

        var change = VideoFrameAnalysis.ComputeChange(frame, frame, width, height);
        var quality = VideoFrameAnalysis.AnalyzeQuality(frame, width, height);
        var hash = VideoFrameAnalysis.ComputePerceptualHash(frame, width, height);

        Assert.Equal(0, change.GlobalDifference);
        Assert.Equal(0, change.LocalDifference);
        Assert.Equal(128, quality.MeanBrightness);
        Assert.Equal(0UL, hash);
    }

    private static void FillRegion(byte[] frame, int regionX, int regionY, byte value)
    {
        var regionWidth = ScanWidth / 8;
        var regionHeight = ScanHeight / 5;
        for (var y = regionY * regionHeight; y < (regionY + 1) * regionHeight; y++)
        {
            for (var x = regionX * regionWidth; x < (regionX + 1) * regionWidth; x++)
            {
                frame[y * ScanWidth + x] = value;
            }
        }
    }

    private static byte[] CreateHorizontalGradient(bool reverse)
    {
        var frame = new byte[ScanWidth * ScanHeight];
        for (var y = 0; y < ScanHeight; y++)
        {
            for (var x = 0; x < ScanWidth; x++)
            {
                var value = (byte)(x * 255 / (ScanWidth - 1));
                frame[y * ScanWidth + x] = reverse ? (byte)(255 - value) : value;
            }
        }

        return frame;
    }
}
