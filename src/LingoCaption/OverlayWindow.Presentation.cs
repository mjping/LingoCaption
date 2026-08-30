using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using LingoCaption.Models;
using LingoCaption.Services;

namespace LingoCaption;

public partial class OverlayWindow
{
    private void ApplyActiveSegmentUpdate(SubtitleUpdate update)
    {
        _latestSegmentSpeechStopped |= update.SpeechStopped;
        if (update.SpeechStopped && _queuedSegmentUpdates.Count > 0)
        {
            var newestUpdate = _queuedSegmentUpdates.Last().Value;
            if (ShouldActivateNewestQueuedSegment(newestUpdate))
            {
                ActivateNewestQueuedSegment();
                return;
            }
        }

        if (update.IsFinal)
        {
            _partialUpdateTimer.Stop();
            _pendingPartialUpdate = null;
            ApplySubtitle(update);
            return;
        }

        var now = DateTimeOffset.Now;
        if (_lastPartialUpdateAppliedAt is not { } lastAppliedAt
            || now - lastAppliedAt >= PartialUpdateInterval)
        {
            _partialUpdateTimer.Stop();
            _pendingPartialUpdate = null;
            ApplySubtitle(update);
            _lastPartialUpdateAppliedAt = now;
            return;
        }

        // 首帧立即显示；高频后续结果按距离上次渲染的剩余时间合并为最新快照。
        _pendingPartialUpdate = update;
        var remaining = PartialUpdateInterval - (now - lastAppliedAt);
        _partialUpdateTimer.Stop();
        _partialUpdateTimer.Interval = remaining > TimeSpan.Zero
            ? remaining
            : TimeSpan.FromMilliseconds(1);
        _partialUpdateTimer.Start();
    }

    private void ApplySubtitle(SubtitleUpdate update)
    {
        if (string.IsNullOrWhiteSpace(update.PrimaryText)
            && string.IsNullOrWhiteSpace(update.SecondaryText))
        {
            ClearSubtitleCore(resetSegmentState: false);
            return;
        }

        var presentedAt = DateTimeOffset.Now;
        // 稳定前缀正常显示，短暂的待确认尾部立即以灰色显示。
        var primaryStableTextLength = update.IsFinal
            ? update.PrimaryText.Length
            : update.PrimaryStableTextLength ?? update.PrimaryText.Length;
        var primaryPredictedStableTextLength = update.IsFinal
            ? update.PrimaryText.Length
            : update.PrimaryPredictedStableTextLength ?? primaryStableTextLength;
        var primaryPresentation = _primaryPaginator.Update(
            update.PrimaryText,
            primaryStableTextLength,
            primaryPredictedStableTextLength,
            GetTentativePreviewEnd(update.PrimaryText, primaryPredictedStableTextLength),
            presentedAt,
            text => FitsAvailableSpace(PrimaryText, text));
        PresentText(_primaryTextPresenter, primaryPresentation, ref _primaryPresentation);

        var secondaryStableTextLength = update.IsFinal
            ? update.SecondaryText.Length
            : update.SecondaryStableTextLength ?? update.SecondaryText.Length;
        var secondaryPredictedStableTextLength = update.IsFinal
            ? update.SecondaryText.Length
            : update.SecondaryPredictedStableTextLength ?? secondaryStableTextLength;
        var secondaryPresentation = _showSecondary
            ? _secondaryPaginator.Update(
                update.SecondaryText,
                secondaryStableTextLength,
                secondaryPredictedStableTextLength,
                GetTentativePreviewEnd(
                    update.SecondaryText,
                    secondaryPredictedStableTextLength),
                presentedAt,
                text => FitsAvailableSpace(SecondaryText, text))
            : SubtitlePagePresentation.Empty;
        PresentText(_secondaryTextPresenter, secondaryPresentation, ref _secondaryPresentation);
        SecondaryText.Visibility = _showSecondary
            && !string.IsNullOrWhiteSpace(secondaryPresentation.Text)
            ? Visibility.Visible
            : Visibility.Collapsed;
        UpdateContinuationBadge();
        SubtitlePanel.Opacity = 1.0;
        SubtitlePanel.Visibility = !string.IsNullOrWhiteSpace(primaryPresentation.Text)
            || (_showSecondary && !string.IsNullOrWhiteSpace(secondaryPresentation.Text))
            ? Visibility.Visible
            : Visibility.Collapsed;

        // 局部结果持续留在屏幕上；最终结果静置一段时间后自动清空。
        _clearTimer.Stop();
        if (update.IsFinal)
        {
            _latestSegmentIsFinal = true;
        }
        if (HasPendingSubtitlePages())
        {
            if (!_pageAdvanceTimer.IsEnabled)
            {
                _pageAdvanceTimer.Start();
            }

            return;
        }

        _pageAdvanceTimer.Stop();
        if (_latestSegmentIsFinal)
        {
            CompleteFinalPresentation();
        }
    }

    private void AdvancePendingPages()
    {
        var now = DateTimeOffset.Now;
        var pageDisplayDuration = GetAdaptivePageDisplayDuration(now);
        if (_primaryPaginator.TryAdvance(
                now,
                pageDisplayDuration,
                MinimumStablePageHoldDuration,
                text => FitsAvailableSpace(PrimaryText, text),
                text => FindLastVisualLineStart(PrimaryText, text),
                out var primaryPresentation))
        {
            PresentText(_primaryTextPresenter, primaryPresentation, ref _primaryPresentation);
            AnimatePageAdvance(PrimaryText);
        }

        if (_showSecondary
            && _secondaryPaginator.TryAdvance(
                now,
                pageDisplayDuration,
                MinimumStablePageHoldDuration,
                text => FitsAvailableSpace(SecondaryText, text),
                findCarryoverStart: null,
                out var secondaryPresentation))
        {
            PresentText(_secondaryTextPresenter, secondaryPresentation, ref _secondaryPresentation);
            SecondaryText.Visibility = string.IsNullOrWhiteSpace(secondaryPresentation.Text)
                ? Visibility.Collapsed
                : Visibility.Visible;
            AnimatePageAdvance(SecondaryText);
        }

        UpdateContinuationBadge();

        if (HasPendingSubtitlePages())
        {
            return;
        }

        _pageAdvanceTimer.Stop();
        if (_latestSegmentIsFinal)
        {
            CompleteFinalPresentation();
        }
        else if (_queuedSegmentUpdates.Count > 0)
        {
            EnsureIncompleteSegmentAdvanceScheduled(now);
        }
    }

    private bool HasPendingSubtitlePages()
    {
        return _primaryPaginator.HasPendingText
            || (_showSecondary && _secondaryPaginator.HasPendingText);
    }

    private void CompleteFinalPresentation()
    {
        if (_queuedSegmentUpdates.Count > 0)
        {
            EnsureIncompleteSegmentAdvanceScheduled(DateTimeOffset.Now);
        }
        else
        {
            _clearTimer.Start();
        }
    }

    private void QueueFutureSegment(SubtitleUpdate update)
    {
        if (_queuedSegmentUpdates.TryGetValue(update.SegmentSequence, out var queuedUpdate)
            && queuedUpdate.IsFinal
            && !update.IsFinal)
        {
            return;
        }

        _queuedSegmentUpdates[update.SegmentSequence] = update;
        _clearTimer.Stop();
        var newestUpdate = _queuedSegmentUpdates.Last().Value;
        if (ShouldActivateNewestQueuedSegment(newestUpdate))
        {
            ActivateNewestQueuedSegment();
            return;
        }

        EnsureIncompleteSegmentAdvanceScheduled(DateTimeOffset.Now);
    }

    private bool ShouldActivateNewestQueuedSegment(SubtitleUpdate update)
    {
        var hasVisibleText = !string.IsNullOrWhiteSpace(update.PrimaryText)
            || (_showSecondary && !string.IsNullOrWhiteSpace(update.SecondaryText));
        if (!hasVisibleText)
        {
            return false;
        }

        if (_queuedSegmentUpdates.Count > MaximumQueuedSegmentsBeforeCatchUp)
        {
            return true;
        }

        var stablePrimaryTextLength = Math.Clamp(
            update.PrimaryStableTextLength ?? update.PrimaryText.Trim().Length,
            0,
            update.PrimaryText.Trim().Length);
        return update.IsFinal
            || update.SpeechStopped
            || _latestSegmentSpeechStopped
            || stablePrimaryTextLength >= ReliableSegmentStableTextLength;
    }

    private void ActivateNewestQueuedSegment()
    {
        if (_queuedSegmentUpdates.Count == 0)
        {
            if (_latestSegmentIsFinal)
            {
                _clearTimer.Start();
            }

            return;
        }

        var newestSegment = _queuedSegmentUpdates.Last().Value;
        _queuedSegmentUpdates.Clear();
        ActivateSegment(newestSegment);
    }

    private void ActivateSegment(SubtitleUpdate update)
    {
        _latestSegmentSequence = update.SegmentSequence;
        _latestSegmentId = update.SegmentId;
        _latestSegmentIsFinal = false;
        _latestSegmentSpeechStopped = false;
        _primaryPaginator.Reset();
        _secondaryPaginator.Reset();
        _primaryPresentation = SubtitlePagePresentation.Empty;
        _secondaryPresentation = SubtitlePagePresentation.Empty;
        ContinuationBadge.Visibility = Visibility.Collapsed;
        _clearTimer.Stop();
        _partialUpdateTimer.Stop();
        _pageAdvanceTimer.Stop();
        _segmentAdvanceTimer.Stop();
        _pendingPartialUpdate = null;
        _lastPartialUpdateAppliedAt = null;
        ApplyActiveSegmentUpdate(update);
    }

    private TimeSpan GetAdaptivePageDisplayDuration(DateTimeOffset now)
    {
        var flowRate = _flowRateEstimator.GetReadingUnitsPerSecond(now);
        var currentPageUnits = Math.Max(
            _primaryPaginator.CurrentPageReadingUnitCount,
            _showSecondary ? _secondaryPaginator.CurrentPageReadingUnitCount : 0);
        var pendingUnits = Math.Max(
            _primaryPaginator.PendingReadingUnitCount,
            _showSecondary ? _secondaryPaginator.PendingReadingUnitCount : 0);
        var baselineSeconds = currentPageUnits
            / Math.Max(flowRate, ComfortableReadingUnitsPerSecond);
        var backlogSeconds = pendingUnits / Math.Max(flowRate, 1);
        var backlogPressure = Math.Clamp(
            (backlogSeconds - BacklogTargetSeconds) / 3,
            0,
            1);
        var queuePressure = Math.Clamp(_queuedSegmentUpdates.Count / 3.0, 0, 1);
        var catchUpPressure = Math.Max(backlogPressure, queuePressure);
        var adjustedSeconds = baselineSeconds
            * (1 - (MaximumCatchUpReduction * catchUpPressure));

        return TimeSpan.FromSeconds(Math.Clamp(
            adjustedSeconds,
            MinimumPageDisplaySeconds,
            MaximumPageDisplaySeconds));
    }

    private TimeSpan GetIncompleteSegmentWaitDuration(DateTimeOffset now)
    {
        return GetAdaptiveSegmentDelay(
            now,
            MinimumIncompleteSegmentWaitDuration,
            MaximumIncompleteSegmentWaitDuration);
    }

    private TimeSpan GetAdaptiveSegmentDelay(
        DateTimeOffset now,
        TimeSpan minimumDelay,
        TimeSpan maximumDelay)
    {
        var flowRate = _flowRateEstimator.GetReadingUnitsPerSecond(now);
        var ratePressure = Math.Clamp(
            (flowRate - ComfortableReadingUnitsPerSecond)
                / (36 - ComfortableReadingUnitsPerSecond),
            0,
            1);
        var queuePressure = Math.Clamp(_queuedSegmentUpdates.Count / 3.0, 0, 1);
        var catchUpPressure = Math.Max(ratePressure, queuePressure);
        var delayMilliseconds = maximumDelay.TotalMilliseconds
            + ((minimumDelay.TotalMilliseconds - maximumDelay.TotalMilliseconds)
                * catchUpPressure);
        return TimeSpan.FromMilliseconds(delayMilliseconds);
    }

    private void ScheduleSegmentAdvance(TimeSpan delay)
    {
        _segmentAdvanceTimer.Stop();
        _segmentAdvanceTimer.Interval = delay;
        _segmentAdvanceTimer.Start();
    }

    private void EnsureIncompleteSegmentAdvanceScheduled(DateTimeOffset now)
    {
        if (!_segmentAdvanceTimer.IsEnabled)
        {
            ScheduleSegmentAdvance(GetIncompleteSegmentWaitDuration(now));
        }
    }

    private static void PresentText(
        SubtitleInlinePresenter presenter,
        SubtitlePagePresentation presentation,
        ref SubtitlePagePresentation currentPresentation)
    {
        var visualContentUnchanged = presentation.Equals(currentPresentation);
        currentPresentation = presentation;
        if (visualContentUnchanged)
        {
            return;
        }

        presenter.Present(presentation);
    }

    private static Brush CreateOpacityBrush(TextBlock textBlock, double opacity)
    {
        var brush = textBlock.Foreground.CloneCurrentValue();
        brush.Opacity = opacity;
        return brush;
    }

    private void UpdateContinuationBadge()
    {
        ContinuationBadge.Visibility = _primaryPresentation.IsContinuation
            && !string.IsNullOrWhiteSpace(_primaryPresentation.Text)
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private static void AnimatePageAdvance(FrameworkElement element)
    {
        if (element.Visibility != Visibility.Visible)
        {
            return;
        }

        var translateTransform = element.RenderTransform as TranslateTransform;
        if (translateTransform is null)
        {
            translateTransform = new TranslateTransform();
            element.RenderTransform = translateTransform;
        }

        var easing = new QuadraticEase { EasingMode = EasingMode.EaseOut };
        translateTransform.BeginAnimation(
            TranslateTransform.YProperty,
            new DoubleAnimation
            {
                From = PageAdvanceVerticalOffset,
                To = 0,
                Duration = PageAdvanceAnimationDuration,
                EasingFunction = easing,
                FillBehavior = FillBehavior.Stop
            });
    }

    private static void ResetPageAnimation(FrameworkElement element)
    {
        element.BeginAnimation(OpacityProperty, null);
        element.Opacity = 1;
        if (element.RenderTransform is not TranslateTransform translateTransform)
        {
            return;
        }

        translateTransform.BeginAnimation(TranslateTransform.YProperty, null);
        translateTransform.Y = 0;
    }

    private void ClearSubtitleCore(bool resetSegmentState)
    {
        _clearTimer.Stop();
        _partialUpdateTimer.Stop();
        _pageAdvanceTimer.Stop();
        _segmentAdvanceTimer.Stop();
        _pendingPartialUpdate = null;
        _lastPartialUpdateAppliedAt = null;
        _primaryTextPresenter.Clear();
        _secondaryTextPresenter.Clear();
        _primaryPresentation = SubtitlePagePresentation.Empty;
        _secondaryPresentation = SubtitlePagePresentation.Empty;
        ResetPageAnimation(PrimaryText);
        ResetPageAnimation(SecondaryText);
        ContinuationBadge.Visibility = Visibility.Collapsed;
        SecondaryText.Visibility = Visibility.Collapsed;
        SubtitlePanel.Visibility = Visibility.Collapsed;

        if (resetSegmentState)
        {
            _latestSegmentId = string.Empty;
            _latestSegmentSequence = -1;
            _latestSegmentIsFinal = false;
            _latestSegmentSpeechStopped = false;
            _queuedSegmentUpdates.Clear();
            _primaryPaginator.Reset();
            _secondaryPaginator.Reset();
            _flowRateEstimator.Reset();
        }
    }

}
