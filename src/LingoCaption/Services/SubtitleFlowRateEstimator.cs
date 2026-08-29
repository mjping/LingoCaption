using LingoCaption.Models;

namespace LingoCaption.Services;

/// <summary>根据流式字幕的有效增量平滑估算当前字幕产出速度。</summary>
internal sealed class SubtitleFlowRateEstimator
{
    private const int MaximumTrackedSegments = 12;
    private const double DefaultReadingUnitsPerSecond = 12;
    private const double MinimumMeasuredReadingUnitsPerSecond = 2;
    private const double MaximumMeasuredReadingUnitsPerSecond = 36;
    private const double SmoothingFactor = 0.3;
    private static readonly TimeSpan MinimumSampleDuration =
        TimeSpan.FromMilliseconds(80);
    private static readonly TimeSpan MaximumSampleDuration =
        TimeSpan.FromSeconds(4);
    private static readonly TimeSpan EstimateFreshDuration =
        TimeSpan.FromSeconds(4);
    private static readonly TimeSpan EstimateDecayDuration =
        TimeSpan.FromSeconds(6);

    private readonly Dictionary<long, SegmentSample> _segmentSamples = [];
    private double _readingUnitsPerSecond = DefaultReadingUnitsPerSecond;
    private DateTimeOffset _lastEstimateAt;
    private bool _hasEstimate;

    public void Observe(SubtitleUpdate update)
    {
        var text = update.PrimaryText.Trim();
        if (text.Length == 0)
        {
            return;
        }

        var speechRate = GetSpeechReadingRate(update, text);
        if (!_segmentSamples.TryGetValue(update.SegmentSequence, out var previous)
            || !string.Equals(previous.SegmentId, update.SegmentId, StringComparison.Ordinal))
        {
            _segmentSamples[update.SegmentSequence] = new SegmentSample(
                update.SegmentId,
                text,
                update.ReceivedAt);
            TrimSegmentSamples();
            if (speechRate is not null)
            {
                ApplyMeasurement(speechRate.Value, update.ReceivedAt);
            }

            return;
        }

        var elapsed = update.ReceivedAt - previous.ReceivedAt;
        if (elapsed <= TimeSpan.Zero)
        {
            return;
        }

        if (elapsed < MinimumSampleDuration)
        {
            // 保留较早样本，让后续更新累积出足够稳定的采样窗口。
            return;
        }

        _segmentSamples[update.SegmentSequence] = new SegmentSample(
            update.SegmentId,
            text,
            update.ReceivedAt);

        double? arrivalRate = null;
        if (elapsed <= MaximumSampleDuration)
        {
            var addedUnits = CountAddedReadingUnits(previous.Text, text);
            if (addedUnits > 0)
            {
                arrivalRate = addedUnits / elapsed.TotalSeconds;
            }
        }

        var measuredRate = arrivalRate is null
            ? speechRate
            : speechRate is null
                ? arrivalRate
                : Math.Max(arrivalRate.Value, speechRate.Value);
        if (measuredRate is null)
        {
            return;
        }

        ApplyMeasurement(measuredRate.Value, update.ReceivedAt);
    }

    private void ApplyMeasurement(double measuredRate, DateTimeOffset measuredAt)
    {
        measuredRate = Math.Clamp(
            measuredRate,
            MinimumMeasuredReadingUnitsPerSecond,
            MaximumMeasuredReadingUnitsPerSecond);
        _readingUnitsPerSecond = _hasEstimate
            ? (_readingUnitsPerSecond * (1 - SmoothingFactor))
                + (measuredRate * SmoothingFactor)
            : measuredRate;
        _lastEstimateAt = measuredAt;
        _hasEstimate = true;
    }

    public double GetReadingUnitsPerSecond(DateTimeOffset now)
    {
        if (!_hasEstimate)
        {
            return DefaultReadingUnitsPerSecond;
        }

        var estimateAge = now - _lastEstimateAt;
        if (estimateAge <= EstimateFreshDuration)
        {
            return _readingUnitsPerSecond;
        }

        var decayProgress = Math.Clamp(
            (estimateAge - EstimateFreshDuration).TotalSeconds
                / EstimateDecayDuration.TotalSeconds,
            0,
            1);
        return _readingUnitsPerSecond
            + ((DefaultReadingUnitsPerSecond - _readingUnitsPerSecond) * decayProgress);
    }

    public void Reset()
    {
        _segmentSamples.Clear();
        _readingUnitsPerSecond = DefaultReadingUnitsPerSecond;
        _lastEstimateAt = default;
        _hasEstimate = false;
    }

    private static int CountAddedReadingUnits(string previousText, string currentText)
    {
        if (currentText.StartsWith(previousText, StringComparison.Ordinal))
        {
            return SubtitleTextMetrics.CountReadingUnits(
                currentText.AsSpan(previousText.Length));
        }

        // 流式结果可能修订未确认尾部；只采纳净增长，避免把改写误判为语速突增。
        return Math.Max(
            0,
            SubtitleTextMetrics.CountReadingUnits(currentText)
                - SubtitleTextMetrics.CountReadingUnits(previousText));
    }

    private static double? GetSpeechReadingRate(SubtitleUpdate update, string text)
    {
        if (update.SpeechDuration is not { } speechDuration
            || speechDuration < TimeSpan.FromMilliseconds(400))
        {
            return null;
        }

        var readingUnits = SubtitleTextMetrics.CountReadingUnits(text);
        return readingUnits == 0
            ? null
            : readingUnits / speechDuration.TotalSeconds;
    }

    private void TrimSegmentSamples()
    {
        while (_segmentSamples.Count > MaximumTrackedSegments)
        {
            _segmentSamples.Remove(_segmentSamples.Keys.Min());
        }
    }

    private sealed record SegmentSample(
        string SegmentId,
        string Text,
        DateTimeOffset ReceivedAt);
}
