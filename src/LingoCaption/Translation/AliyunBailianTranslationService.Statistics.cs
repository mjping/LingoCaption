using System.Diagnostics;
using LingoCaption.Models;

namespace LingoCaption.Translation;

public sealed partial class AliyunBailianTranslationService
{
    private void ResetStatistics(int vadSilenceDurationMilliseconds)
    {
        Interlocked.Exchange(ref _submittedAudioBytes, 0);
        Interlocked.Exchange(ref _droppedAudioBytes, 0);
        Interlocked.Exchange(ref _droppedAudioFrameCount, 0);
        Interlocked.Exchange(ref _suppressedSilentAudioBytes, 0);
        Interlocked.Exchange(ref _suppressedSilentAudioFrameCount, 0);
        lock (_statisticsSync)
        {
            _detectedSegmentCount = 0;
            _completedSegmentCount = 0;
            _failedSegmentCount = 0;
            _providerErrorCount = 0;
            _vadSilenceDurationMilliseconds = vadSilenceDurationMilliseconds;
            _totalFirstResultLatencyMilliseconds = 0;
            _firstResultLatencySampleCount = 0;
            _totalFinalResultLatencyMilliseconds = 0;
            _finalResultLatencySampleCount = 0;
            _lastTransportStatisticsPublishedTimestamp = 0;
        }
    }

    private TranslationSessionStatistics CreateStatisticsSnapshot()
    {
        lock (_statisticsSync)
        {
            return new TranslationSessionStatistics(
                _detectedSegmentCount,
                _completedSegmentCount,
                _failedSegmentCount,
                _providerErrorCount,
                Interlocked.Read(ref _submittedAudioBytes),
                Interlocked.Read(ref _droppedAudioBytes),
                Volatile.Read(ref _droppedAudioFrameCount),
                Interlocked.Read(ref _suppressedSilentAudioBytes),
                Volatile.Read(ref _suppressedSilentAudioFrameCount),
                _vadSilenceDurationMilliseconds,
                _firstResultLatencySampleCount == 0
                    ? null
                    : _totalFirstResultLatencyMilliseconds / _firstResultLatencySampleCount,
                _finalResultLatencySampleCount == 0
                    ? null
                    : _totalFinalResultLatencyMilliseconds / _finalResultLatencySampleCount);
        }
    }

    private void PublishStatistics()
    {
        StatisticsUpdated?.Invoke(this, CreateStatisticsSnapshot());
    }

    private void TryPublishTransportStatistics()
    {
        var now = Stopwatch.GetTimestamp();
        var shouldPublish = false;
        lock (_statisticsSync)
        {
            if (_lastTransportStatisticsPublishedTimestamp == 0
                || Stopwatch.GetElapsedTime(_lastTransportStatisticsPublishedTimestamp, now)
                    >= TimeSpan.FromMilliseconds(TransportStatisticsPublishIntervalMs))
            {
                _lastTransportStatisticsPublishedTimestamp = now;
                shouldPublish = true;
            }
        }

        if (shouldPublish)
        {
            PublishStatistics();
        }
    }

}
