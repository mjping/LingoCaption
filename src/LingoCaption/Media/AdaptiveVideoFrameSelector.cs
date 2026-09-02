using LingoCaption.Models;

namespace LingoCaption.Media;

/// <summary>把低清扫描信号转换为有界、去重且覆盖时间轴的最终关键帧计划。</summary>
internal static class AdaptiveVideoFrameSelector
{
    internal static readonly TimeSpan WindowDuration = TimeSpan.FromMinutes(10);
    internal static readonly TimeSpan ScanInterval = TimeSpan.FromSeconds(2);
    internal static readonly TimeSpan CandidateMergeDistance = TimeSpan.FromSeconds(1);
    internal static readonly TimeSpan WeakSceneConfirmationDistance = TimeSpan.FromSeconds(2);

    internal const double SceneCandidateFloor = 0.20;
    internal const double StrongSceneThreshold = 0.30;
    internal const double GlobalChangeFloor = 0.025;
    internal const double LocalChangeFloor = 0.04;

    internal static SamplingProfile GetProfile(VideoFrameSamplingPreset preset)
    {
        return preset switch
        {
            VideoFrameSamplingPreset.Fast => new SamplingProfile(
                TimeSpan.FromSeconds(60),
                TimeSpan.FromSeconds(3),
                18,
                0.55,
                3.5,
                12),
            VideoFrameSamplingPreset.Balanced => new SamplingProfile(
                TimeSpan.FromSeconds(50),
                TimeSpan.FromSeconds(2.5),
                36,
                0.40,
                3.0,
                8),
            VideoFrameSamplingPreset.Detailed => new SamplingProfile(
                TimeSpan.FromSeconds(45),
                TimeSpan.FromSeconds(2),
                60,
                0.30,
                2.5,
                5),
            _ => throw new ArgumentOutOfRangeException(nameof(preset), preset, "未知的视频分析强度。")
        };
    }

    internal static IReadOnlyList<FrameCandidate> BuildCandidates(
        TimeSpan windowStart,
        TimeSpan windowEnd,
        IReadOnlyList<ScanSample> samples,
        IReadOnlyList<SceneCandidate> sceneCandidates,
        VideoFrameSamplingPreset preset)
    {
        if (windowEnd <= windowStart)
        {
            return [];
        }

        var profile = GetProfile(preset);
        var orderedSamples = samples
            .Where(sample => sample.Timestamp >= windowStart && sample.Timestamp < windowEnd)
            .OrderBy(sample => sample.Timestamp)
            .ToArray();
        var globalThreshold = VideoFrameAnalysis.ComputeRobustThreshold(
            orderedSamples.Select(sample => sample.GlobalDifference).ToArray(),
            GlobalChangeFloor,
            profile.RobustThresholdFactor);
        var localThreshold = VideoFrameAnalysis.ComputeRobustThreshold(
            orderedSamples.Select(sample => sample.LocalDifference).ToArray(),
            LocalChangeFloor,
            profile.RobustThresholdFactor);

        var candidates = new List<FrameCandidate>();
        for (var index = 0; index < orderedSamples.Length; index++)
        {
            var sample = orderedSamples[index];
            var strength = Math.Max(
                sample.GlobalDifference / globalThreshold,
                sample.LocalDifference / localThreshold);
            if (strength <= 1)
            {
                continue;
            }

            var previousStrength = index == 0
                ? double.NegativeInfinity
                : Math.Max(
                    orderedSamples[index - 1].GlobalDifference / globalThreshold,
                    orderedSamples[index - 1].LocalDifference / localThreshold);
            var nextStrength = index == orderedSamples.Length - 1
                ? double.NegativeInfinity
                : Math.Max(
                    orderedSamples[index + 1].GlobalDifference / globalThreshold,
                    orderedSamples[index + 1].LocalDifference / localThreshold);
            if (strength <= previousStrength || strength < nextStrength)
            {
                continue;
            }

            candidates.Add(new FrameCandidate(
                sample.Timestamp,
                strength,
                0,
                sample.LocalDifference > localThreshold,
                FrameCandidateKind.Change));
        }

        var changeCandidates = candidates.ToArray();
        foreach (var scene in sceneCandidates
                     .Where(scene => scene.Timestamp >= windowStart && scene.Timestamp < windowEnd)
                     .OrderBy(scene => scene.Timestamp))
        {
            var isStrong = scene.Score >= StrongSceneThreshold;
            var matchingChange = changeCandidates
                .Where(candidate =>
                    (candidate.Timestamp - scene.Timestamp).Duration()
                    <= WeakSceneConfirmationDistance)
                .MaxBy(candidate => candidate.ChangeScore);
            if (!isStrong && matchingChange is null)
            {
                continue;
            }

            candidates.Add(new FrameCandidate(
                scene.Timestamp,
                matchingChange?.ChangeScore ?? 0,
                scene.Score,
                matchingChange?.HasSignificantLocalChange == true,
                FrameCandidateKind.Scene));
        }

        var halfSafeInterval = TimeSpan.FromTicks(profile.SafeObservationInterval.Ticks / 2);
        for (var timestamp = windowStart + halfSafeInterval;
             timestamp < windowEnd;
             timestamp += profile.SafeObservationInterval)
        {
            candidates.Add(new FrameCandidate(timestamp, 0, 0, false, FrameCandidateKind.Safety));
        }

        var windowLength = windowEnd - windowStart;
        foreach (var fraction in new[] { 0.25, 0.5, 0.75 })
        {
            candidates.Add(new FrameCandidate(
                windowStart + TimeSpan.FromTicks((long)(windowLength.Ticks * fraction)),
                0,
                0,
                false,
                FrameCandidateKind.Safety | FrameCandidateKind.Fallback));
        }

        var merged = MergeCandidates(candidates);
        var shortlistLimit = profile.MaximumFramesPerWindow * 3;
        return LimitByTimeBuckets(merged, windowStart, windowEnd, profile.MaximumFramesPerWindow, shortlistLimit);
    }

    internal static IReadOnlyList<RefinedFrameCandidate> SelectFrames(
        IReadOnlyList<RefinedFrameCandidate> candidates,
        VideoFrameSamplingPreset preset)
    {
        if (candidates.Count == 0)
        {
            return [];
        }

        var profile = GetProfile(preset);
        var validCandidates = candidates.Where(candidate => !candidate.Quality.IsBlank).ToArray();
        if (validCandidates.Length == 0)
        {
            return
            [
                SelectFallbackCandidates(candidates)
                    .OrderByDescending(candidate => candidate.Quality.Sharpness)
                    .ThenByDescending(candidate => candidate.Stability)
                    .ThenByDescending(candidate => ComputeExposureScore(candidate.Quality))
                    .ThenBy(candidate => candidate.Timestamp)
                    .First()
            ];
        }

        var pool = validCandidates;
        var selected = new List<RefinedFrameCandidate>();
        var remaining = pool
            .OrderBy(candidate => candidate.Timestamp)
            .ToList();
        var minimumSharpness = remaining.Min(candidate => candidate.Quality.Sharpness);
        var maximumSharpness = remaining.Max(candidate => candidate.Quality.Sharpness);

        while (remaining.Count > 0 && selected.Count < profile.MaximumFramesPerWindow)
        {
            RefinedFrameCandidate? best = null;
            var bestScore = double.NegativeInfinity;
            foreach (var candidate in remaining)
            {
                if (selected.Any(existing =>
                        (existing.Timestamp - candidate.Timestamp).Duration()
                        < profile.MinimumFrameSeparation))
                {
                    continue;
                }

                var hashDistance = selected.Count == 0
                    ? 64
                    : selected.Min(existing => VideoFrameAnalysis.HammingDistance(
                        existing.PerceptualHash,
                        candidate.PerceptualHash));
                if (selected.Count > 0
                    && hashDistance <= profile.DuplicateHashDistance
                    && !candidate.HasSignificantLocalChange)
                {
                    continue;
                }

                var novelty = selected.Count == 0
                    ? 1
                    : Math.Clamp(hashDistance / 32d, 0, 1);
                var nearestDistance = selected.Count == 0
                    ? profile.SafeObservationInterval
                    : selected.Min(existing =>
                        (existing.Timestamp - candidate.Timestamp).Duration());
                var coverage = Math.Clamp(
                    nearestDistance.TotalSeconds / profile.SafeObservationInterval.TotalSeconds,
                    0,
                    1);
                var change = Math.Clamp((candidate.ChangeScore - 1) / 2, 0, 1);
                var scene = Math.Clamp(candidate.SceneScore, 0, 1);
                var sharpness = Normalize(
                    candidate.Quality.Sharpness,
                    minimumSharpness,
                    maximumSharpness);
                var exposure = ComputeExposureScore(candidate.Quality);
                var score = 0.25 * novelty
                            + 0.20 * change
                            + 0.15 * scene
                            + 0.15 * sharpness
                            + 0.10 * candidate.Stability
                            + 0.05 * exposure
                            + 0.10 * coverage;
                if (score > bestScore
                    || Math.Abs(score - bestScore) < 0.000_001
                    && (best is null || candidate.Timestamp < best.Timestamp))
                {
                    best = candidate;
                    bestScore = score;
                }
            }

            if (best is null || selected.Count > 0 && bestScore < profile.SelectionStopThreshold)
            {
                break;
            }

            selected.Add(best);
            remaining.Remove(best);
        }

        return selected.OrderBy(candidate => candidate.Timestamp).ToArray();
    }

    private static RefinedFrameCandidate[] SelectFallbackCandidates(
        IReadOnlyList<RefinedFrameCandidate> candidates)
    {
        var windowStart = candidates.Min(candidate => candidate.WindowStart);
        var windowEnd = candidates.Max(candidate => candidate.WindowEnd);
        var windowLength = windowEnd - windowStart;
        return new[] { 0.25, 0.5, 0.75 }
            .Select(fraction =>
            {
                var target = windowStart
                             + TimeSpan.FromTicks((long)(windowLength.Ticks * fraction));
                return candidates
                    .OrderBy(candidate => (candidate.Timestamp - target).Duration())
                    .ThenBy(candidate => candidate.Timestamp)
                    .First();
            })
            .Distinct()
            .ToArray();
    }

    private static IReadOnlyList<FrameCandidate> MergeCandidates(
        IEnumerable<FrameCandidate> candidates)
    {
        var result = new List<FrameCandidate>();
        foreach (var candidate in candidates.OrderBy(candidate => candidate.Timestamp))
        {
            if (result.Count == 0
                || candidate.Timestamp - result[^1].Timestamp >= CandidateMergeDistance)
            {
                result.Add(candidate);
                continue;
            }

            var previous = result[^1];
            var preferCandidateTimestamp = candidate.SceneScore > previous.SceneScore
                                           || candidate.SceneScore == previous.SceneScore
                                           && candidate.ChangeScore > previous.ChangeScore;
            result[^1] = new FrameCandidate(
                preferCandidateTimestamp ? candidate.Timestamp : previous.Timestamp,
                Math.Max(previous.ChangeScore, candidate.ChangeScore),
                Math.Max(previous.SceneScore, candidate.SceneScore),
                previous.HasSignificantLocalChange || candidate.HasSignificantLocalChange,
                previous.Kind | candidate.Kind);
        }

        return result;
    }

    private static IReadOnlyList<FrameCandidate> LimitByTimeBuckets(
        IReadOnlyList<FrameCandidate> candidates,
        TimeSpan windowStart,
        TimeSpan windowEnd,
        int bucketCount,
        int limit)
    {
        if (candidates.Count <= limit)
        {
            return candidates.OrderBy(candidate => candidate.Timestamp).ToArray();
        }

        var reserved = candidates
            .Where(candidate => candidate.Kind.HasFlag(FrameCandidateKind.Fallback))
            .OrderBy(candidate => candidate.Timestamp)
            .ToArray();
        var selectionLimit = Math.Max(0, limit - reserved.Length);

        var windowTicks = Math.Max(1, (windowEnd - windowStart).Ticks);
        var buckets = Enumerable.Range(0, bucketCount)
            .Select(_ => new List<FrameCandidate>())
            .ToArray();
        foreach (var candidate in candidates.Where(candidate =>
                     !candidate.Kind.HasFlag(FrameCandidateKind.Fallback)))
        {
            var relativeTicks = Math.Clamp(
                (candidate.Timestamp - windowStart).Ticks,
                0,
                windowTicks - 1);
            var bucketIndex = (int)Math.Min(
                bucketCount - 1,
                relativeTicks * bucketCount / windowTicks);
            buckets[bucketIndex].Add(candidate);
        }

        var orderedBuckets = buckets
            .Select(bucket => bucket
                .OrderByDescending(GetPreliminaryPriority)
                .ThenBy(candidate => candidate.Timestamp)
                .ToArray())
            .ToArray();
        var selected = new List<FrameCandidate>(selectionLimit);
        for (var rank = 0; selected.Count < selectionLimit; rank++)
        {
            var added = false;
            foreach (var bucket in orderedBuckets)
            {
                if (rank >= bucket.Length)
                {
                    continue;
                }

                selected.Add(bucket[rank]);
                added = true;
                if (selected.Count == selectionLimit)
                {
                    break;
                }
            }

            if (!added)
            {
                break;
            }
        }

        return selected
            .Concat(reserved)
            .OrderBy(candidate => candidate.Timestamp)
            .ToArray();
    }

    private static double GetPreliminaryPriority(FrameCandidate candidate)
    {
        return 0.45 * Math.Clamp(candidate.ChangeScore / 3, 0, 1)
               + 0.45 * Math.Clamp(candidate.SceneScore, 0, 1)
               + (candidate.Kind.HasFlag(FrameCandidateKind.Safety) ? 0.10 : 0);
    }

    private static double Normalize(double value, double minimum, double maximum)
    {
        return maximum - minimum < 0.000_001
            ? 1
            : Math.Clamp((value - minimum) / (maximum - minimum), 0, 1);
    }

    private static double ComputeExposureScore(VideoFrameAnalysis.QualityMetrics quality)
    {
        var centeredBrightness = 1 - Math.Abs(quality.MeanBrightness - 127.5) / 127.5;
        return Math.Clamp(centeredBrightness * 0.7 + Math.Clamp(quality.Contrast / 64, 0, 1) * 0.3, 0, 1);
    }

    internal sealed record SamplingProfile(
        TimeSpan SafeObservationInterval,
        TimeSpan MinimumFrameSeparation,
        int MaximumFramesPerWindow,
        double SelectionStopThreshold,
        double RobustThresholdFactor,
        int DuplicateHashDistance);

    internal sealed record ScanSample(
        TimeSpan Timestamp,
        double GlobalDifference,
        double LocalDifference);

    [Flags]
    internal enum FrameCandidateKind
    {
        Change = 1,
        Scene = 2,
        Safety = 4,
        Fallback = 8
    }

    internal sealed record FrameCandidate(
        TimeSpan Timestamp,
        double ChangeScore,
        double SceneScore,
        bool HasSignificantLocalChange,
        FrameCandidateKind Kind);

    internal sealed record RefinedFrameCandidate(
        TimeSpan WindowStart,
        TimeSpan WindowEnd,
        TimeSpan Timestamp,
        double ChangeScore,
        double SceneScore,
        bool HasSignificantLocalChange,
        VideoFrameAnalysis.QualityMetrics Quality,
        double Stability,
        ulong PerceptualHash);

    internal sealed record SceneCandidate(TimeSpan Timestamp, double Score);
}
