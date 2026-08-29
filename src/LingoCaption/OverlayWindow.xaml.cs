using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using LingoCaption.Models;
using LingoCaption.Services;

namespace LingoCaption;

/// <summary>显示流式主字幕和可选辅助字幕的透明置顶窗口。</summary>
public partial class OverlayWindow : Window
{
    // 扩展窗口样式使字幕不抢焦点，并且不出现在任务切换列表中。
    private const int GwlExStyle = -20;
    private const int WsExToolWindow = 0x00000080;
    private const int WsExNoActivate = 0x08000000;
    private const double PrimaryOnlyMaxHeight = 126;
    private const double PrimaryWithSecondaryMaxHeight = 84;
    private const double SecondaryMaxHeight = 48;
    private const double SubtitleTextAreaWidth = 900;
    private const int PrimaryMaximumLines = 2;
    private const int SecondaryMaximumLines = 1;
    private const double SubtitleLineHeightRatio = 1.2;
    private const double ComfortableReadingUnitsPerSecond = 12;
    private const double MinimumPageDisplaySeconds = 0.55;
    private const double MaximumPageDisplaySeconds = 1.8;
    private const double BacklogTargetSeconds = 1.5;
    private const double MaximumCatchUpReduction = 0.35;
    private const double ContextTextOpacity = 0.28;
    private const double MaximumTentativeTailDisplayUnits = 8;
    private const double PageAdvanceVerticalOffset = 6;
    private static readonly Brush TentativeTextForeground = Brushes.DarkGray;
    private static readonly TimeSpan PartialUpdateInterval = TimeSpan.FromMilliseconds(150);
    private static readonly TimeSpan PageAdvanceCheckInterval = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan MinimumStablePageHoldDuration =
        TimeSpan.FromMilliseconds(400);
    private static readonly TimeSpan PageAdvanceAnimationDuration =
        TimeSpan.FromMilliseconds(180);
    private static readonly TimeSpan MinimumFinalSegmentHoldDuration =
        TimeSpan.FromMilliseconds(350);
    private static readonly TimeSpan MaximumFinalSegmentHoldDuration =
        TimeSpan.FromMilliseconds(800);
    private static readonly TimeSpan MinimumIncompleteSegmentWaitDuration =
        TimeSpan.FromMilliseconds(700);
    private static readonly TimeSpan MaximumIncompleteSegmentWaitDuration =
        TimeSpan.FromSeconds(2);

    private readonly DispatcherTimer _clearTimer;
    private readonly DispatcherTimer _partialUpdateTimer;
    private readonly DispatcherTimer _pageAdvanceTimer;
    private readonly DispatcherTimer _segmentAdvanceTimer;
    private readonly SubtitleTextPaginator _primaryPaginator = new();
    private readonly SubtitleTextPaginator _secondaryPaginator = new();
    private readonly SubtitleFlowRateEstimator _flowRateEstimator = new();
    private readonly SortedDictionary<long, SubtitleUpdate> _queuedSegmentUpdates = [];
    private readonly SubtitleInlinePresenter _primaryTextPresenter;
    private readonly SubtitleInlinePresenter _secondaryTextPresenter;
    private TranslationSessionOptions.SessionMode _mode =
        TranslationSessionOptions.SessionMode.Translation;
    private bool _showSecondary;
    private SubtitleUpdate? _pendingPartialUpdate;
    private DateTimeOffset? _lastPartialUpdateAppliedAt;
    private SubtitlePagePresentation _primaryPresentation = SubtitlePagePresentation.Empty;
    private SubtitlePagePresentation _secondaryPresentation = SubtitlePagePresentation.Empty;
    private string _latestSegmentId = string.Empty;
    private long _latestSegmentSequence = -1;
    private bool _latestSegmentIsFinal;

    public OverlayWindow()
    {
        InitializeComponent();
        _primaryTextPresenter = new SubtitleInlinePresenter(PrimaryText);
        _secondaryTextPresenter = new SubtitleInlinePresenter(SecondaryText);
        _clearTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        _clearTimer.Tick += (_, _) =>
        {
            ClearSubtitleCore(resetSegmentState: false);
        };
        _partialUpdateTimer = new DispatcherTimer { Interval = PartialUpdateInterval };
        _partialUpdateTimer.Tick += (_, _) =>
        {
            _partialUpdateTimer.Stop();
            var update = _pendingPartialUpdate;
            _pendingPartialUpdate = null;
            if (update is not null)
            {
                ApplySubtitle(update);
                _lastPartialUpdateAppliedAt = DateTimeOffset.Now;
            }
        };
        _pageAdvanceTimer = new DispatcherTimer { Interval = PageAdvanceCheckInterval };
        _pageAdvanceTimer.Tick += (_, _) => AdvancePendingPages();
        _segmentAdvanceTimer = new DispatcherTimer();
        _segmentAdvanceTimer.Tick += (_, _) =>
        {
            _segmentAdvanceTimer.Stop();
            ActivateNextQueuedSegment();
        };
    }

    public void Configure(
        TranslationSessionOptions.SessionMode mode,
        bool showSource,
        double fontSize)
    {
        _mode = mode;
        _showSecondary = mode == TranslationSessionOptions.SessionMode.Translation && showSource;
        PrimaryText.FontSize = Math.Clamp(fontSize, 22, 58);
        SecondaryText.FontSize = Math.Clamp(fontSize * 0.58, 16, 28);
        PrimaryText.LineHeight = Math.Ceiling(PrimaryText.FontSize * SubtitleLineHeightRatio);
        SecondaryText.LineHeight = Math.Ceiling(SecondaryText.FontSize * SubtitleLineHeightRatio);
        PrimaryText.MaxHeight = _showSecondary
            ? Math.Min(
                PrimaryWithSecondaryMaxHeight,
                PrimaryText.LineHeight * PrimaryMaximumLines)
            : Math.Min(
                PrimaryOnlyMaxHeight,
                PrimaryText.LineHeight * PrimaryMaximumLines);
        SecondaryText.MaxHeight = Math.Min(
            SecondaryMaxHeight,
            SecondaryText.LineHeight * SecondaryMaximumLines);
        SecondaryText.Visibility = _showSecondary
            && !string.IsNullOrWhiteSpace(_secondaryPresentation.Text)
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    public void UpdateSubtitle(SubtitleUpdate update)
    {
        // 保留线程保护，使窗口也能安全接收绕过 MainWindow 的未来提供商回调。
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => UpdateSubtitle(update));
            return;
        }

        _flowRateEstimator.Observe(update);

        if (_latestSegmentSequence < 0)
        {
            ActivateSegment(update);
            return;
        }

        if (update.SegmentSequence < _latestSegmentSequence)
        {
            return;
        }

        var isActiveSegment = update.SegmentSequence == _latestSegmentSequence
            && string.Equals(update.SegmentId, _latestSegmentId, StringComparison.Ordinal);
        if (!isActiveSegment)
        {
            QueueFutureSegment(update);
            return;
        }

        if (_latestSegmentIsFinal && !update.IsFinal)
        {
            return;
        }

        ApplyActiveSegmentUpdate(update);
    }

    private void ApplyActiveSegmentUpdate(SubtitleUpdate update)
    {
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

    public void ClearSubtitle()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(ClearSubtitle);
            return;
        }

        ClearSubtitleCore(resetSegmentState: true);
    }

    public void ShowSession()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(ShowSession);
            return;
        }

        ClearSubtitleCore(resetSegmentState: true);
        _primaryTextPresenter.ShowStableText("正在监听系统声音…");
        SubtitlePanel.Opacity = 0.86;
        SubtitlePanel.Visibility = Visibility.Visible;
        ShowOverlay();
    }

    public void HideSession()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(HideSession);
            return;
        }

        ClearSubtitleCore(resetSegmentState: true);
        Hide();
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
            _segmentAdvanceTimer.Stop();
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
            ScheduleSegmentAdvance(GetIncompleteSegmentWaitDuration(now));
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
            ScheduleSegmentAdvance(GetFinalSegmentHoldDuration(DateTimeOffset.Now));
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
        if (HasPendingSubtitlePages())
        {
            return;
        }

        if (_latestSegmentIsFinal && !_segmentAdvanceTimer.IsEnabled)
        {
            ScheduleSegmentAdvance(GetFinalSegmentHoldDuration(DateTimeOffset.Now));
        }
        else if (!_segmentAdvanceTimer.IsEnabled)
        {
            ScheduleSegmentAdvance(GetIncompleteSegmentWaitDuration(DateTimeOffset.Now));
        }
    }

    private void ActivateNextQueuedSegment()
    {
        if (_queuedSegmentUpdates.Count == 0)
        {
            if (_latestSegmentIsFinal)
            {
                _clearTimer.Start();
            }

            return;
        }

        var nextSegment = _queuedSegmentUpdates.First();
        _queuedSegmentUpdates.Remove(nextSegment.Key);
        ActivateSegment(nextSegment.Value);
    }

    private void ActivateSegment(SubtitleUpdate update)
    {
        _latestSegmentSequence = update.SegmentSequence;
        _latestSegmentId = update.SegmentId;
        _latestSegmentIsFinal = false;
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

        if (!_latestSegmentIsFinal && _queuedSegmentUpdates.Count > 0)
        {
            ScheduleSegmentAdvance(GetIncompleteSegmentWaitDuration(DateTimeOffset.Now));
        }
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

    private TimeSpan GetFinalSegmentHoldDuration(DateTimeOffset now)
    {
        return GetAdaptiveSegmentDelay(
            now,
            MinimumFinalSegmentHoldDuration,
            MaximumFinalSegmentHoldDuration);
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
            _queuedSegmentUpdates.Clear();
            _primaryPaginator.Reset();
            _secondaryPaginator.Reset();
            _flowRateEstimator.Reset();
        }
    }

    private static bool FitsAvailableSpace(TextBlock textBlock, string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return true;
        }

        return CreateFormattedText(textBlock, text).Height <= textBlock.MaxHeight + 0.5;
    }

    private static int GetTentativePreviewEnd(string text, int predictedStableTextLength)
    {
        if (string.IsNullOrEmpty(text))
        {
            return 0;
        }

        predictedStableTextLength = Math.Clamp(
            predictedStableTextLength,
            0,
            text.Length);
        if (predictedStableTextLength >= text.Length)
        {
            return text.Length;
        }

        return SubtitleTextMetrics.FindEndAtDisplayUnitLimit(
            text,
            predictedStableTextLength,
            MaximumTentativeTailDisplayUnits);
    }

    private static int FindLastVisualLineStart(TextBlock textBlock, string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return 0;
        }

        var lineHeight = GetEffectiveLineHeight(textBlock);
        if (textBlock.MaxHeight + 0.5 < lineHeight * 2)
        {
            return text.Length;
        }

        if (CreateFormattedText(textBlock, text).Height <= lineHeight + 0.5)
        {
            return 0;
        }

        var low = 1;
        var high = text.Length;
        var firstLineEnd = 0;
        while (low <= high)
        {
            var middle = low + ((high - low) / 2);
            var candidateEnd = NormalizeTextEnd(text, middle);
            var fitsOneLine = CreateFormattedText(textBlock, text[..candidateEnd]).Height
                <= lineHeight + 0.5;
            if (fitsOneLine)
            {
                firstLineEnd = candidateEnd;
                low = middle + 1;
            }
            else
            {
                high = middle - 1;
            }
        }

        var lastLineStart = Math.Clamp(firstLineEnd, 0, text.Length);
        if (lastLineStart > 0
            && lastLineStart < text.Length
            && IsLatinWordCharacter(text[lastLineStart - 1])
            && IsLatinWordCharacter(text[lastLineStart]))
        {
            while (lastLineStart > 0
                && IsLatinWordCharacter(text[lastLineStart - 1]))
            {
                lastLineStart--;
            }
        }

        while (lastLineStart < text.Length && char.IsWhiteSpace(text[lastLineStart]))
        {
            lastLineStart++;
        }

        return lastLineStart;
    }

    private static int NormalizeTextEnd(string text, int endIndex)
    {
        endIndex = Math.Clamp(endIndex, 1, text.Length);
        if (endIndex < text.Length && char.IsLowSurrogate(text[endIndex]))
        {
            endIndex++;
        }

        return Math.Min(endIndex, text.Length);
    }

    private static bool IsLatinWordCharacter(char value)
    {
        return value <= '\u024f' && char.IsLetterOrDigit(value);
    }

    private static double GetEffectiveLineHeight(TextBlock textBlock)
    {
        return double.IsNaN(textBlock.LineHeight)
            ? Math.Ceiling(textBlock.FontSize * SubtitleLineHeightRatio)
            : textBlock.LineHeight;
    }

    private static FormattedText CreateFormattedText(TextBlock textBlock, string text)
    {

        var availableWidth = textBlock.ActualWidth;
        if (availableWidth <= 0 || double.IsNaN(availableWidth))
        {
            availableWidth = SubtitleTextAreaWidth;
        }

        var formattedText = new FormattedText(
            text,
            CultureInfo.CurrentUICulture,
            textBlock.FlowDirection,
            new Typeface(
                textBlock.FontFamily,
                textBlock.FontStyle,
                textBlock.FontWeight,
                textBlock.FontStretch),
            textBlock.FontSize,
            textBlock.Foreground,
            VisualTreeHelper.GetDpi(textBlock).PixelsPerDip)
        {
            MaxTextWidth = availableWidth,
            LineHeight = GetEffectiveLineHeight(textBlock)
        };

        return formattedText;
    }

    public void ShowPreview()
    {
        var isTranslation = _mode == TranslationSessionOptions.SessionMode.Translation;
        UpdateSubtitle(isTranslation
            ? new SubtitleUpdate(
                "实时翻译窗口已准备就绪。",
                _showSecondary ? "The translation overlay is ready." : string.Empty,
                true,
                DateTimeOffset.Now,
                "preview",
                0)
            : new SubtitleUpdate(
                "实时字幕窗口已准备就绪。",
                string.Empty,
                true,
                DateTimeOffset.Now,
                "preview",
                0));
        ShowOverlay();
    }

    private void ShowOverlay()
    {
        if (!IsVisible)
        {
            Show();
        }
    }

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        // 使用工作区而非完整屏幕尺寸，避免字幕覆盖任务栏。
        var workArea = SystemParameters.WorkArea;
        Left = workArea.Left + (workArea.Width - ActualWidth) / 2;
        Top = workArea.Bottom - ActualHeight - 48;

        // WPF 没有公开禁止激活的完整窗口样式组合，因此在句柄创建后设置 Win32 样式。
        var handle = new WindowInteropHelper(this).Handle;
        var currentStyle = GetWindowLongPtr(handle, GwlExStyle).ToInt64();
        SetWindowLongPtr(
            handle,
            GwlExStyle,
            new IntPtr(currentStyle | WsExNoActivate | WsExToolWindow));
    }

    private void SubtitlePanel_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed)
        {
            DragMove();
        }
    }

    private sealed class SubtitleInlinePresenter
    {
        private readonly Run _contextRun;
        private readonly Run _stableRun = new();
        private readonly Run _tentativeRun = new()
        {
            Foreground = TentativeTextForeground
        };

        public SubtitleInlinePresenter(TextBlock textBlock)
        {
            _contextRun = new Run
            {
                Foreground = CreateOpacityBrush(textBlock, ContextTextOpacity),
                FontWeight = FontWeights.Normal
            };
            textBlock.Inlines.Add(_contextRun);
            textBlock.Inlines.Add(_stableRun);
            textBlock.Inlines.Add(_tentativeRun);
        }

        public void Present(SubtitlePagePresentation presentation)
        {
            if (presentation.Text.Length == 0)
            {
                Clear();
                return;
            }

            var contextTextLength = Math.Clamp(
                presentation.ContextTextLength,
                0,
                presentation.Text.Length);
            var predictedStableTextLength = Math.Clamp(
                presentation.PredictedStableTextLength,
                contextTextLength,
                presentation.Text.Length);
            var contextText = presentation.Text[..contextTextLength];
            if (contextTextLength > 0 && contextTextLength < presentation.Text.Length)
            {
                contextText += Environment.NewLine;
            }

            SetText(_contextRun, contextText);
            SetText(
                _stableRun,
                presentation.Text[contextTextLength..predictedStableTextLength]);
            SetText(_tentativeRun, presentation.Text[predictedStableTextLength..]);
        }

        public void ShowStableText(string text)
        {
            SetText(_contextRun, string.Empty);
            SetText(_stableRun, text);
            SetText(_tentativeRun, string.Empty);
        }

        public void Clear()
        {
            SetText(_contextRun, string.Empty);
            SetText(_stableRun, string.Empty);
            SetText(_tentativeRun, string.Empty);
        }

        private static void SetText(Run run, string text)
        {
            if (!string.Equals(run.Text, text, StringComparison.Ordinal))
            {
                run.Text = text;
            }
        }
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr windowHandle, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr(IntPtr windowHandle, int index, IntPtr newValue);
}
