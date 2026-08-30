using System.Diagnostics;
using System.Text.Json;
using LingoCaption.Models;

namespace LingoCaption.Translation;

public sealed partial class AliyunBailianTranslationService
{
    private void BeginSubtitleSegment(JsonElement root)
    {
        var inputItemId = ReadString(root, "item_id");
        if (string.IsNullOrWhiteSpace(inputItemId))
        {
            return;
        }

        var segment = GetOrCreateSubtitleSegment(inputItemId);
        if (segment.SpeechStarted)
        {
            return;
        }

        segment.SpeechStarted = true;
        segment.SpeechStartedTimestamp = Stopwatch.GetTimestamp();
        lock (_statisticsSync)
        {
            _detectedSegmentCount++;
        }
        PublishStatistics();
    }

    private void MarkSubtitleSegmentStopped(JsonElement root)
    {
        var inputItemId = ReadString(root, "item_id");
        if (_subtitleSegments.TryGetValue(inputItemId, out var segment))
        {
            segment.SpeechStopped = true;
            segment.SpeechStoppedTimestamp = Stopwatch.GetTimestamp();
            PublishSubtitle(segment);
        }
    }

    private void TryLockDetectedSourceLanguage(JsonElement root, string transcript)
    {
        var language = ReadString(root, "language");
        if (string.IsNullOrWhiteSpace(transcript) || string.IsNullOrWhiteSpace(language))
        {
            return;
        }

        lock (_stateSync)
        {
            if (!_isRunning
                || !_shouldLockDetectedSourceLanguage
                || _sourceLanguageLockStarted
                || _socket is null
                || _sessionCancellation is null)
            {
                return;
            }

            _sourceLanguageLockStarted = true;
            var sourceLanguageLockUpdated = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            _sourceLanguageLockUpdated = sourceLanguageLockUpdated;
            _sourceLanguageLockTask = LockDetectedSourceLanguageAsync(
                _socket,
                _sessionMode,
                language,
                _requestSourceText,
                sourceLanguageLockUpdated,
                _sessionCancellation.Token);
        }
    }

    private async Task LockDetectedSourceLanguageAsync(
        IRealtimeWebSocketConnection socket,
        TranslationSessionOptions.SessionMode mode,
        string language,
        bool requestSourceText,
        TaskCompletionSource<bool> sourceLanguageLockUpdated,
        CancellationToken cancellationToken)
    {
        using var updateTimeout = new CancellationTokenSource(ConnectionTimeout);
        using var updateCancellation = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            updateTimeout.Token);
        try
        {
            await SendJsonAsync(
                socket,
                CreateSourceLanguageLockUpdate(mode, language, requestSourceText),
                updateCancellation.Token);
            await sourceLanguageLockUpdated.Task.WaitAsync(updateCancellation.Token);

            var reportSuccess = false;
            lock (_stateSync)
            {
                if (ReferenceEquals(_socket, socket) && _isRunning)
                {
                    _shouldLockDetectedSourceLanguage = false;
                    reportSuccess = true;
                }
            }

            if (reportSuccess)
            {
                StatusChanged?.Invoke(this, $"已检测并锁定源语言：{language}");
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // 会话停止时取消待发送的锁定更新属于正常清理路径。
        }
        catch (Exception)
        {
            var retryOnNextSegment = false;
            lock (_stateSync)
            {
                if (ReferenceEquals(_socket, socket) && _isRunning)
                {
                    _sourceLanguageLockStarted = false;
                    retryOnNextSegment = true;
                }
            }

            if (retryOnNextSegment)
            {
                StatusChanged?.Invoke(this, "源语言锁定失败，将在下一段语音后重试");
            }
        }
    }

    private void RegisterConversationItem(JsonElement root)
    {
        if (!root.TryGetProperty("item", out var item))
        {
            return;
        }

        var itemId = ReadString(item, "id");
        var role = ReadString(item, "role");
        if (string.IsNullOrWhiteSpace(itemId))
        {
            return;
        }

        if (string.Equals(role, "user", StringComparison.Ordinal))
        {
            GetOrCreateSubtitleSegment(itemId);
            return;
        }

        if (!string.Equals(role, "assistant", StringComparison.Ordinal))
        {
            return;
        }

        var inputItemId = ReadString(root, "previous_item_id");
        if (string.IsNullOrWhiteSpace(inputItemId))
        {
            return;
        }

        GetOrCreateSubtitleSegment(inputItemId);
        _translationItemSegments[itemId] = inputItemId;
    }

    private SubtitleSegmentState? GetInputSubtitleSegment(JsonElement root)
    {
        var inputItemId = ReadString(root, "item_id");
        return string.IsNullOrWhiteSpace(inputItemId)
            ? null
            : GetOrCreateSubtitleSegment(inputItemId);
    }

    private SubtitleSegmentState? GetTranslationSubtitleSegment(JsonElement root)
    {
        var translationItemId = ReadString(root, "item_id");
        if (string.IsNullOrWhiteSpace(translationItemId)
            || !_translationItemSegments.TryGetValue(translationItemId, out var inputItemId))
        {
            return null;
        }

        return _subtitleSegments.TryGetValue(inputItemId, out var segment)
            ? segment
            : null;
    }

    private void RegisterResponseSegment(JsonElement root, SubtitleSegmentState segment)
    {
        var responseId = ReadString(root, "response_id");
        if (!string.IsNullOrWhiteSpace(responseId))
        {
            _responseSegments[responseId] = segment.Id;
        }
    }

    private void HandleResponseDone(JsonElement root)
    {
        if (_sessionMode != TranslationSessionOptions.SessionMode.Translation
            || !root.TryGetProperty("response", out var response))
        {
            return;
        }

        var responseId = ReadString(response, "id");
        string? segmentId = null;
        if (!string.IsNullOrWhiteSpace(responseId))
        {
            _responseSegments.TryGetValue(responseId, out segmentId);
        }

        if (segmentId is null
            && response.TryGetProperty("output", out var output)
            && output.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in output.EnumerateArray())
            {
                var translationItemId = ReadString(item, "id");
                if (_translationItemSegments.TryGetValue(translationItemId, out segmentId))
                {
                    break;
                }
            }
        }

        if (segmentId is null
            || !_subtitleSegments.TryGetValue(segmentId, out var segment))
        {
            return;
        }

        var responseCompleted = string.Equals(
            ReadString(response, "status"),
            "completed",
            StringComparison.Ordinal);
        var resultCompleted = responseCompleted
            && segment.PrimaryIsFinal
            && !string.IsNullOrWhiteSpace(segment.PrimaryText);
        SetSegmentOutcome(
            segment,
            resultCompleted ? SegmentOutcome.Completed : SegmentOutcome.Failed);
        if (!resultCompleted)
        {
            StatusChanged?.Invoke(this, "当前翻译片段未完整完成");
        }
    }

    private void HandleTranscriptionFailure(JsonElement root)
    {
        var segment = GetInputSubtitleSegment(root);
        if (segment is null)
        {
            return;
        }

        if (_sessionMode == TranslationSessionOptions.SessionMode.Caption)
        {
            segment.PrimaryHypothesisStabilizer.Reset();
            SetSegmentOutcome(segment, SegmentOutcome.Failed);
            return;
        }

        if (_requestSourceText)
        {
            // 原文失败不应阻止已经完成的译文进入最终显示状态。
            segment.SecondaryStableTextLength = segment.SecondaryText.Length;
            segment.SecondaryPredictedStableTextLength = segment.SecondaryText.Length;
            segment.SecondaryHypothesisStabilizer.Reset();
            segment.SecondaryIsFinal = true;
            PublishSubtitle(segment);
        }
    }

    private void RecordFirstResultLatency(SubtitleSegmentState segment, string text)
    {
        if (segment.FirstResultLatencyRecorded
            || segment.SpeechStartedTimestamp == 0
            || string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        segment.FirstResultLatencyRecorded = true;
        var elapsed = Stopwatch.GetElapsedTime(segment.SpeechStartedTimestamp).TotalMilliseconds;
        lock (_statisticsSync)
        {
            _totalFirstResultLatencyMilliseconds += elapsed;
            _firstResultLatencySampleCount++;
        }
        PublishStatistics();
    }

    private void RecordFinalResultLatency(SubtitleSegmentState segment)
    {
        if (segment.FinalResultLatencyRecorded || segment.SpeechStoppedTimestamp == 0)
        {
            return;
        }

        segment.FinalResultLatencyRecorded = true;
        var elapsed = Stopwatch.GetElapsedTime(segment.SpeechStoppedTimestamp).TotalMilliseconds;
        lock (_statisticsSync)
        {
            _totalFinalResultLatencyMilliseconds += elapsed;
            _finalResultLatencySampleCount++;
        }
        PublishStatistics();
    }

    private void SetSegmentOutcome(SubtitleSegmentState segment, SegmentOutcome outcome)
    {
        if (segment.Outcome == outcome)
        {
            return;
        }

        lock (_statisticsSync)
        {
            if (segment.Outcome == SegmentOutcome.Completed)
            {
                _completedSegmentCount--;
            }
            else if (segment.Outcome == SegmentOutcome.Failed)
            {
                _failedSegmentCount--;
            }

            segment.Outcome = outcome;
            if (outcome == SegmentOutcome.Completed)
            {
                _completedSegmentCount++;
            }
            else if (outcome == SegmentOutcome.Failed)
            {
                _failedSegmentCount++;
            }
        }
        PublishStatistics();
    }

    private void FinalizePendingSegments()
    {
        foreach (var segment in _subtitleSegments.Values
                     .Where(segment => segment.SpeechStarted
                                       && segment.Outcome == SegmentOutcome.Pending)
                     .ToArray())
        {
            SetSegmentOutcome(segment, SegmentOutcome.Failed);
        }
    }

    private SubtitleSegmentState GetOrCreateSubtitleSegment(string segmentId)
    {
        if (_subtitleSegments.TryGetValue(segmentId, out var existingSegment))
        {
            return existingSegment;
        }

        var segment = new SubtitleSegmentState(segmentId, ++_nextSubtitleSegmentSequence);
        _subtitleSegments.Add(segmentId, segment);
        _subtitleSegmentOrder.Enqueue(segmentId);
        TrimSubtitleSegments();
        return segment;
    }

    private void TrimSubtitleSegments()
    {
        while (_subtitleSegments.Count > MaxRetainedSubtitleSegments
               && _subtitleSegmentOrder.TryDequeue(out var expiredSegmentId))
        {
            _subtitleSegments.Remove(expiredSegmentId);
            foreach (var translationItemId in _translationItemSegments
                         .Where(entry => string.Equals(
                             entry.Value,
                             expiredSegmentId,
                             StringComparison.Ordinal))
                         .Select(entry => entry.Key)
                         .ToArray())
            {
                _translationItemSegments.Remove(translationItemId);
            }

            foreach (var responseId in _responseSegments
                         .Where(entry => string.Equals(
                             entry.Value,
                             expiredSegmentId,
                             StringComparison.Ordinal))
                         .Select(entry => entry.Key)
                         .ToArray())
            {
                _responseSegments.Remove(responseId);
            }
        }
    }

    private void PublishSubtitle(SubtitleSegmentState segment)
    {
        // 同一语音段的原文和译文到达顺序不固定，因此每次发布该段的完整快照。
        if (string.IsNullOrWhiteSpace(segment.PrimaryText)
            && string.IsNullOrWhiteSpace(segment.SecondaryText))
        {
            return;
        }

        var primaryText = segment.PrimaryText.Trim();
        var secondaryText = segment.SecondaryText.Trim();
        var primaryStableTextLength = GetPublishedStableTextLength(
            segment.PrimaryText,
            segment.PrimaryStableTextLength);
        var secondaryStableTextLength = GetPublishedStableTextLength(
            segment.SecondaryText,
            segment.SecondaryStableTextLength);
        var primaryPredictedStableTextLength = GetPublishedStableTextLength(
            segment.PrimaryText,
            Math.Max(
                segment.PrimaryStableTextLength,
                segment.PrimaryPredictedStableTextLength));
        var secondaryPredictedStableTextLength = GetPublishedStableTextLength(
            segment.SecondaryText,
            Math.Max(
                segment.SecondaryStableTextLength,
                segment.SecondaryPredictedStableTextLength));
        var isFinal = segment.PrimaryIsFinal
            && (!_requestSourceText || segment.SecondaryIsFinal);
        if (string.Equals(primaryText, segment.LastPublishedPrimaryText, StringComparison.Ordinal)
            && string.Equals(
                secondaryText,
                segment.LastPublishedSecondaryText,
                StringComparison.Ordinal)
            && isFinal == segment.LastPublishedIsFinal
            && segment.SpeechStopped == segment.LastPublishedSpeechStopped
            && primaryStableTextLength == segment.LastPublishedPrimaryStableTextLength
            && secondaryStableTextLength == segment.LastPublishedSecondaryStableTextLength
            && primaryPredictedStableTextLength
                == segment.LastPublishedPrimaryPredictedStableTextLength
            && secondaryPredictedStableTextLength
                == segment.LastPublishedSecondaryPredictedStableTextLength)
        {
            return;
        }

        segment.LastPublishedPrimaryText = primaryText;
        segment.LastPublishedSecondaryText = secondaryText;
        segment.LastPublishedIsFinal = isFinal;
        segment.LastPublishedSpeechStopped = segment.SpeechStopped;
        segment.LastPublishedPrimaryStableTextLength = primaryStableTextLength;
        segment.LastPublishedSecondaryStableTextLength = secondaryStableTextLength;
        segment.LastPublishedPrimaryPredictedStableTextLength =
            primaryPredictedStableTextLength;
        segment.LastPublishedSecondaryPredictedStableTextLength =
            secondaryPredictedStableTextLength;
        SubtitleUpdated?.Invoke(
            this,
            new SubtitleUpdate(
                primaryText,
                secondaryText,
                isFinal,
                DateTimeOffset.Now,
                segment.Id,
                segment.Sequence,
                GetSpeechDuration(segment),
                primaryStableTextLength,
                secondaryStableTextLength,
                primaryPredictedStableTextLength,
                secondaryPredictedStableTextLength,
                SpeechStopped: segment.SpeechStopped));
    }

    private static int GetPublishedStableTextLength(string text, int stableTextLength)
    {
        var leadingWhitespaceLength = text.Length - text.TrimStart().Length;
        return Math.Clamp(
            stableTextLength - leadingWhitespaceLength,
            0,
            text.Trim().Length);
    }

    private static TimeSpan? GetSpeechDuration(SubtitleSegmentState segment)
    {
        if (segment.SpeechStartedTimestamp == 0)
        {
            return null;
        }

        var endTimestamp = segment.SpeechStoppedTimestamp == 0
            ? Stopwatch.GetTimestamp()
            : segment.SpeechStoppedTimestamp;
        return endTimestamp <= segment.SpeechStartedTimestamp
            ? null
            : Stopwatch.GetElapsedTime(segment.SpeechStartedTimestamp, endTimestamp);
    }

    private void ResetSubtitleState()
    {
        // 自动重连也会进入这里；只重置协议状态，字幕序号要在服务实例内持续递增。
        _subtitleSegments.Clear();
        _translationItemSegments.Clear();
        _responseSegments.Clear();
        _subtitleSegmentOrder.Clear();
    }

    private string SanitizeProviderMessage(string message)
    {
        foreach (var value in new[] { _providerOptions.ApiKey, _providerOptions.WorkspaceId })
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                message = message.Replace(value.Trim(), "***", StringComparison.OrdinalIgnoreCase);
            }
        }

        return message;
    }

}
