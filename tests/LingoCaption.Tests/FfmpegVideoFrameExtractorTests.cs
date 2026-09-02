using LingoCaption.Media;
using LingoCaption.Models;

namespace LingoCaption.Tests;

public sealed class FfmpegVideoFrameExtractorTests
{
    [Theory]
    [InlineData(VideoFrameSamplingPreset.Fast, 60, 3, 18, 0.55, 3.5, 12)]
    [InlineData(VideoFrameSamplingPreset.Balanced, 50, 2.5, 36, 0.40, 3.0, 8)]
    [InlineData(VideoFrameSamplingPreset.Detailed, 45, 2, 60, 0.30, 2.5, 5)]
    public void SamplingProfile_UsesConfiguredBudgets(
        VideoFrameSamplingPreset preset,
        double safeIntervalSeconds,
        double minimumSeparationSeconds,
        int maximumFrames,
        double stopThreshold,
        double robustFactor,
        int duplicateDistance)
    {
        var profile = AdaptiveVideoFrameSelector.GetProfile(preset);

        Assert.Equal(TimeSpan.FromSeconds(safeIntervalSeconds), profile.SafeObservationInterval);
        Assert.Equal(TimeSpan.FromSeconds(minimumSeparationSeconds), profile.MinimumFrameSeparation);
        Assert.Equal(maximumFrames, profile.MaximumFramesPerWindow);
        Assert.Equal(stopThreshold, profile.SelectionStopThreshold);
        Assert.Equal(robustFactor, profile.RobustThresholdFactor);
        Assert.Equal(duplicateDistance, profile.DuplicateHashDistance);
    }

    [Fact]
    public void BuildCandidates_UsesAdaptiveLocalPeakAndConfirmsWeakScene()
    {
        var samples = Enumerable.Range(0, 12)
            .Select(index => new AdaptiveVideoFrameSelector.ScanSample(
                TimeSpan.FromSeconds(index * 2),
                index == 5 ? 0.20 : 0.005,
                index == 5 ? 0.30 : 0.008))
            .ToArray();
        var scenes = new[]
        {
            new AdaptiveVideoFrameSelector.SceneCandidate(TimeSpan.FromSeconds(10.5), 0.25),
            new AdaptiveVideoFrameSelector.SceneCandidate(TimeSpan.FromSeconds(18), 0.25),
            new AdaptiveVideoFrameSelector.SceneCandidate(TimeSpan.FromSeconds(20), 0.8)
        };

        var candidates = AdaptiveVideoFrameSelector.BuildCandidates(
            TimeSpan.Zero,
            TimeSpan.FromSeconds(24),
            samples,
            scenes,
            VideoFrameSamplingPreset.Balanced);

        Assert.Contains(candidates, candidate =>
            candidate.Timestamp == TimeSpan.FromSeconds(10.5)
            && candidate.SceneScore == 0.25
            && candidate.HasSignificantLocalChange);
        Assert.DoesNotContain(candidates, candidate =>
            candidate.Timestamp == TimeSpan.FromSeconds(18)
            && candidate.SceneScore > 0);
        Assert.Contains(candidates, candidate =>
            candidate.Timestamp == TimeSpan.FromSeconds(20)
            && candidate.SceneScore == 0.8);
    }

    [Fact]
    public void BuildCandidates_DoesNotTreatZeroMadBaselineAsAChangePeak()
    {
        var samples = Enumerable.Range(0, 10)
            .Select(index => new AdaptiveVideoFrameSelector.ScanSample(
                TimeSpan.FromSeconds(index * 2),
                GlobalDifference: 0.05,
                LocalDifference: 0.08))
            .ToArray();

        var candidates = AdaptiveVideoFrameSelector.BuildCandidates(
            TimeSpan.Zero,
            TimeSpan.FromSeconds(20),
            samples,
            [],
            VideoFrameSamplingPreset.Balanced);

        Assert.All(candidates, candidate =>
            Assert.Equal(
                0,
                (int)(candidate.Kind
                      & (AdaptiveVideoFrameSelector.FrameCandidateKind.Change
                         | AdaptiveVideoFrameSelector.FrameCandidateKind.Scene))));
    }

    [Fact]
    public void BuildCandidates_CollapsesEqualStrengthPeakPlateau()
    {
        var samples = Enumerable.Range(0, 10)
            .Select(index => index is 4 or 5 ? 0.20 : 0.005)
            .Select((difference, index) => new AdaptiveVideoFrameSelector.ScanSample(
                TimeSpan.FromSeconds(index * 2),
                difference,
                difference))
            .ToArray();

        var candidates = AdaptiveVideoFrameSelector.BuildCandidates(
            TimeSpan.Zero,
            TimeSpan.FromSeconds(20),
            samples,
            [],
            VideoFrameSamplingPreset.Balanced);

        var changes = candidates
            .Where(candidate => candidate.Kind.HasFlag(
                AdaptiveVideoFrameSelector.FrameCandidateKind.Change))
            .ToArray();
        Assert.Single(changes);
        Assert.Equal(TimeSpan.FromSeconds(8), changes[0].Timestamp);
    }

    [Fact]
    public void BuildCandidates_CapsShortlistAndKeepsTimelineCoverage()
    {
        var scenes = Enumerable.Range(0, 300)
            .Select(index => new AdaptiveVideoFrameSelector.SceneCandidate(
                TimeSpan.FromSeconds(index * 2),
                0.9))
            .ToArray();

        var candidates = AdaptiveVideoFrameSelector.BuildCandidates(
            TimeSpan.Zero,
            TimeSpan.FromMinutes(10),
            [],
            scenes,
            VideoFrameSamplingPreset.Balanced);

        Assert.Equal(36 * 3, candidates.Count);
        Assert.Contains(candidates, candidate => candidate.Timestamp < TimeSpan.FromMinutes(3));
        Assert.Contains(candidates, candidate =>
            candidate.Timestamp >= TimeSpan.FromMinutes(3)
            && candidate.Timestamp < TimeSpan.FromMinutes(7));
        Assert.Contains(candidates, candidate => candidate.Timestamp >= TimeSpan.FromMinutes(7));
        Assert.Equal(
            3,
            candidates.Count(candidate => candidate.Kind.HasFlag(
                AdaptiveVideoFrameSelector.FrameCandidateKind.Fallback)));
    }

    [Theory]
    [InlineData(VideoFrameSamplingPreset.Fast, 18)]
    [InlineData(VideoFrameSamplingPreset.Balanced, 36)]
    [InlineData(VideoFrameSamplingPreset.Detailed, 60)]
    public void SelectFrames_RespectsPresetCap(
        VideoFrameSamplingPreset preset,
        int expectedMaximum)
    {
        var candidates = Enumerable.Range(0, 90)
            .Select(index => CreateRefinedCandidate(
                TimeSpan.FromSeconds(index * 5),
                changeScore: 4,
                sceneScore: 0.9,
                hash: (ulong)index,
                hasLocalChange: true))
            .ToArray();

        var selected = AdaptiveVideoFrameSelector.SelectFrames(candidates, preset);

        Assert.Equal(expectedMaximum, selected.Count);
        Assert.Equal(
            expectedMaximum,
            selected.Select(candidate => candidate.Timestamp).Distinct().Count());
    }

    [Fact]
    public void SelectFrames_DoesNotFillStaticVideoWithDuplicateFrames()
    {
        var candidates = Enumerable.Range(0, 12)
            .Select(index => CreateRefinedCandidate(
                TimeSpan.FromSeconds(25 + index * 50),
                changeScore: 0,
                sceneScore: 0,
                hash: 0x1234UL,
                hasLocalChange: false))
            .ToArray();

        var selected = AdaptiveVideoFrameSelector.SelectFrames(
            candidates,
            VideoFrameSamplingPreset.Balanced);

        Assert.Single(selected);
    }

    [Fact]
    public void SelectFrames_PreservesLocalChangeDespiteSimilarGlobalHash()
    {
        var candidates = Enumerable.Range(0, 5)
            .Select(index => CreateRefinedCandidate(
                TimeSpan.FromSeconds(index * 50),
                changeScore: 4,
                sceneScore: 0.7,
                hash: 0x1234UL,
                hasLocalChange: true))
            .ToArray();

        var selected = AdaptiveVideoFrameSelector.SelectFrames(
            candidates,
            VideoFrameSamplingPreset.Balanced);

        Assert.Equal(5, selected.Count);
    }

    [Fact]
    public void SelectFrames_EnforcesMinimumFrameSeparation()
    {
        var candidates = new[] { 0d, 1d, 4d }
            .Select((seconds, index) => CreateRefinedCandidate(
                TimeSpan.FromSeconds(seconds),
                changeScore: 4,
                sceneScore: 0.8,
                hash: (ulong)index,
                hasLocalChange: true))
            .ToArray();

        var selected = AdaptiveVideoFrameSelector.SelectFrames(
            candidates,
            VideoFrameSamplingPreset.Balanced);

        Assert.Equal(2, selected.Count);
        Assert.True(selected[1].Timestamp - selected[0].Timestamp >= TimeSpan.FromSeconds(2.5));
    }

    [Fact]
    public void SelectFrames_UsesPresetStopThreshold()
    {
        var candidates = new[]
        {
            CreateRefinedCandidate(
                TimeSpan.Zero,
                changeScore: 0,
                sceneScore: 0,
                hash: 0,
                hasLocalChange: false),
            CreateRefinedCandidate(
                TimeSpan.FromMinutes(2),
                changeScore: 0,
                sceneScore: 0,
                hash: (1UL << 13) - 1,
                hasLocalChange: false)
        };

        var fast = AdaptiveVideoFrameSelector.SelectFrames(
            candidates,
            VideoFrameSamplingPreset.Fast);
        var detailed = AdaptiveVideoFrameSelector.SelectFrames(
            candidates,
            VideoFrameSamplingPreset.Detailed);

        Assert.Single(fast);
        Assert.Equal(2, detailed.Count);
    }

    [Fact]
    public void SelectFrames_StillReturnsOneWhenEveryCandidateIsBlank()
    {
        var candidate = CreateRefinedCandidate(
            TimeSpan.FromMinutes(5),
            changeScore: 0,
            sceneScore: 0,
            hash: 0,
            hasLocalChange: false,
            isBlank: true);

        var selected = AdaptiveVideoFrameSelector.SelectFrames(
            [candidate],
            VideoFrameSamplingPreset.Balanced);

        Assert.Same(candidate, Assert.Single(selected));
    }

    [Fact]
    public void SelectFrames_UsesQuarterPointsWhenEveryCandidateIsBlank()
    {
        var candidates = new[] { 30, 150, 300, 450, 570 }
            .Select(seconds => CreateRefinedCandidate(
                TimeSpan.FromSeconds(seconds),
                changeScore: 0,
                sceneScore: 0,
                hash: (ulong)seconds,
                hasLocalChange: false,
                isBlank: true))
            .ToArray();

        var selected = AdaptiveVideoFrameSelector.SelectFrames(
            candidates,
            VideoFrameSamplingPreset.Balanced);

        Assert.Equal(TimeSpan.FromSeconds(150), Assert.Single(selected).Timestamp);
    }

    [Fact]
    public void BuildWindowPlans_BoundsTwelveHourInput()
    {
        var scanResult = new FfmpegVideoFrameExtractor.ScanResult([], []);

        var windows = FfmpegVideoFrameExtractor.BuildWindowPlans(
            TimeSpan.FromHours(12),
            scanResult,
            VideoFrameSamplingPreset.Detailed);

        Assert.Equal(72, windows.Count);
        Assert.All(windows, window => Assert.InRange(window.Candidates.Count, 1, 60 * 3));
    }

    [Fact]
    public void SceneCandidateAccumulator_BoundsEachWindowWhileScanning()
    {
        var accumulator = new FfmpegVideoFrameExtractor.SceneCandidateAccumulator(
            TimeSpan.FromMinutes(20),
            VideoFrameSamplingPreset.Balanced);
        for (var window = 0; window < 2; window++)
        {
            for (var index = 0; index < 300; index++)
            {
                accumulator.Add(new AdaptiveVideoFrameSelector.SceneCandidate(
                    TimeSpan.FromMinutes(window * 10) + TimeSpan.FromSeconds(index * 2),
                    0.2 + index / 1000d));
            }
        }

        var candidates = accumulator.GetCandidates();

        Assert.Equal(2 * 36 * 3, candidates.Count);
        Assert.Equal(
            [108, 108],
            candidates
                .GroupBy(candidate => (int)(candidate.Timestamp.TotalMinutes / 10))
                .Select(group => group.Count())
                .ToArray());
        Assert.Contains(candidates, candidate => candidate.Timestamp < TimeSpan.FromMinutes(1));
        Assert.Contains(candidates, candidate => candidate.Timestamp > TimeSpan.FromMinutes(19));
    }

    [Fact]
    public void GetRefinementOffsets_PrefersChangeOffsetsForMergedCandidate()
    {
        var safetyOffsets = FfmpegVideoFrameExtractor.GetRefinementOffsets(
            AdaptiveVideoFrameSelector.FrameCandidateKind.Safety
            | AdaptiveVideoFrameSelector.FrameCandidateKind.Fallback);
        var mergedOffsets = FfmpegVideoFrameExtractor.GetRefinementOffsets(
            AdaptiveVideoFrameSelector.FrameCandidateKind.Change
            | AdaptiveVideoFrameSelector.FrameCandidateKind.Safety);

        Assert.Equal(
            [TimeSpan.Zero, TimeSpan.FromSeconds(0.35)],
            safetyOffsets);
        Assert.Equal(
            [
                TimeSpan.FromSeconds(0.35),
                TimeSpan.FromSeconds(0.65),
                TimeSpan.FromSeconds(1)
            ],
            mergedOffsets);
    }

    [Fact]
    public void RemoveCrossWindowDuplicate_RemovesOnlyWhenBothWindowsKeepAnotherFrame()
    {
        var previous = new List<AdaptiveVideoFrameSelector.RefinedFrameCandidate>
        {
            CreateRefinedCandidate(TimeSpan.FromSeconds(500), 3, 0.5, 1, false),
            CreateRefinedCandidate(TimeSpan.FromSeconds(590), 3, 0.5, 9, false)
        };
        var current = new List<AdaptiveVideoFrameSelector.RefinedFrameCandidate>
        {
            CreateRefinedCandidate(TimeSpan.FromSeconds(610), 3, 0.5, 9, false),
            CreateRefinedCandidate(TimeSpan.FromSeconds(700), 3, 0.5, 2, false)
        };

        FfmpegVideoFrameExtractor.RemoveCrossWindowDuplicate(
            previous,
            current,
            VideoFrameSamplingPreset.Balanced);

        Assert.Single(current);
        Assert.Equal(TimeSpan.FromSeconds(700), current[0].Timestamp);

        var onlyCurrentFrame = new List<AdaptiveVideoFrameSelector.RefinedFrameCandidate>
        {
            CreateRefinedCandidate(TimeSpan.FromSeconds(610), 3, 0.5, 9, false)
        };
        FfmpegVideoFrameExtractor.RemoveCrossWindowDuplicate(
            previous,
            onlyCurrentFrame,
            VideoFrameSamplingPreset.Balanced);

        Assert.Single(onlyCurrentFrame);
    }

    [Fact]
    public void RemoveCrossWindowDuplicate_EnforcesBoundarySpacingWithoutEmptyingAWindow()
    {
        var previous = new List<AdaptiveVideoFrameSelector.RefinedFrameCandidate>
        {
            CreateRefinedCandidate(TimeSpan.FromSeconds(500), 3, 0.5, 1, false),
            CreateRefinedCandidate(TimeSpan.FromSeconds(599), 3, 0.5, 2, false)
        };
        var current = new List<AdaptiveVideoFrameSelector.RefinedFrameCandidate>
        {
            CreateRefinedCandidate(TimeSpan.FromSeconds(600), 3, 0.5, 4, true),
            CreateRefinedCandidate(TimeSpan.FromSeconds(610), 3, 0.5, 8, true)
        };

        FfmpegVideoFrameExtractor.RemoveCrossWindowDuplicate(
            previous,
            current,
            VideoFrameSamplingPreset.Balanced);

        Assert.Equal(TimeSpan.FromSeconds(610), current[0].Timestamp);
        Assert.True(current[0].Timestamp - previous[^1].Timestamp >= TimeSpan.FromSeconds(2.5));

        var onePrevious = new List<AdaptiveVideoFrameSelector.RefinedFrameCandidate>
        {
            CreateRefinedCandidate(TimeSpan.FromSeconds(599), 3, 0.5, 2, false)
        };
        var oneCurrent = new List<AdaptiveVideoFrameSelector.RefinedFrameCandidate>
        {
            CreateRefinedCandidate(TimeSpan.FromSeconds(600), 3, 0.5, 4, true)
        };
        FfmpegVideoFrameExtractor.RemoveCrossWindowDuplicate(
            onePrevious,
            oneCurrent,
            VideoFrameSamplingPreset.Balanced);

        Assert.Single(onePrevious);
        Assert.Single(oneCurrent);
        Assert.True(
            oneCurrent[0].Timestamp - onePrevious[0].Timestamp
            >= TimeSpan.FromSeconds(2.5));
    }

    [Fact]
    public void ParseSceneCandidates_ReadsTimestampAndScorePairs()
    {
        const string output = """
            frame:0    pts:15360   pts_time:10
            lavfi.scene_score=0.456000
            frame:1    pts:30720   pts_time:20.5
            lavfi.scene_score=0.789000
            """;

        var candidates = FfmpegVideoFrameExtractor.ParseSceneCandidates(output);

        Assert.Collection(
            candidates,
            item =>
            {
                Assert.Equal(TimeSpan.FromSeconds(10), item.Timestamp);
                Assert.Equal(0.456, item.Score);
            },
            item =>
            {
                Assert.Equal(TimeSpan.FromSeconds(20.5), item.Timestamp);
                Assert.Equal(0.789, item.Score);
            });
    }

    private static AdaptiveVideoFrameSelector.RefinedFrameCandidate CreateRefinedCandidate(
        TimeSpan timestamp,
        double changeScore,
        double sceneScore,
        ulong hash,
        bool hasLocalChange,
        bool isBlank = false)
    {
        return new AdaptiveVideoFrameSelector.RefinedFrameCandidate(
            TimeSpan.Zero,
            TimeSpan.FromMinutes(10),
            timestamp,
            changeScore,
            sceneScore,
            hasLocalChange,
            new VideoFrameAnalysis.QualityMetrics(
                Sharpness: 0.5,
                MeanBrightness: 127,
                Contrast: 48,
                DarkPixelRatio: 0,
                BrightPixelRatio: 0,
                IsBlank: isBlank),
            Stability: 1,
            PerceptualHash: hash);
    }
}
