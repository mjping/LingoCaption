namespace LingoCaption.Services;

/// <summary>当前字幕页的上下文、服务端确认边界、预测稳定边界与续页状态。</summary>
internal readonly record struct SubtitlePagePresentation(
    string Text,
    int ContextTextLength,
    int StableTextLength,
    int PredictedStableTextLength,
    bool IsContinuation)
{
    public static SubtitlePagePresentation Empty { get; } =
        new(string.Empty, 0, 0, 0, false);
}

/// <summary>将持续增长的语音段文本按顺序分页，确保每段文字至少上屏一次。</summary>
internal sealed class SubtitleTextPaginator
{
    private const double MinimumNaturalBoundaryFillRatio = 0.9;

    private string _lastText = string.Empty;
    // pageStart 可包含上一页最后一行；pageContentStart 始终指向本页首次出现的内容。
    private int _pageStart;
    private int _pageContentStart;
    private int _pageEnd;
    private int _stableTextLength;
    private int _predictedStableTextLength;
    private int _maximumVisibleTextLength;
    private DateTimeOffset _pageStartedAt;
    private DateTimeOffset? _pageFullyStableAt;

    public bool HasPendingText =>
        FindNextContentStart(_lastText, _pageEnd) < _lastText.Length;

    public int CurrentPageReadingUnitCount
    {
        get
        {
            if (_lastText.Length == 0)
            {
                return 0;
            }

            var contentStart = Math.Clamp(_pageContentStart, _pageStart, _pageEnd);
            return SubtitleTextMetrics.CountReadingUnits(
                _lastText.AsSpan(contentStart, _pageEnd - contentStart));
        }
    }

    public int PendingReadingUnitCount => _lastText.Length == 0
        ? 0
        : SubtitleTextMetrics.CountReadingUnits(_lastText.AsSpan(_pageEnd));

    public SubtitlePagePresentation Update(
        string text,
        int stableTextLength,
        int predictedStableTextLength,
        int maximumVisibleTextLength,
        DateTimeOffset receivedAt,
        Func<string, bool> fitsAvailableSpace)
    {
        ArgumentNullException.ThrowIfNull(fitsAvailableSpace);

        var normalizedText = text.Trim();
        if (normalizedText.Length == 0)
        {
            Reset();
            return SubtitlePagePresentation.Empty;
        }

        var previousPresentation = CreateCurrentPresentation();
        var pageTimingRestarted = false;
        _stableTextLength = Math.Clamp(stableTextLength, 0, normalizedText.Length);
        _predictedStableTextLength = Math.Clamp(
            predictedStableTextLength,
            _stableTextLength,
            normalizedText.Length);
        _maximumVisibleTextLength = Math.Clamp(
            maximumVisibleTextLength,
            0,
            normalizedText.Length);

        if (_lastText.Length == 0)
        {
            _lastText = normalizedText;
            _pageStart = 0;
            _pageContentStart = 0;
            _pageStartedAt = receivedAt;
            RebuildCurrentPage(fitsAvailableSpace);
            pageTimingRestarted = true;
        }
        else
        {
            var previousText = _lastText;
            var previousPageHadPendingText = HasPendingText;
            var commonPrefixLength = GetCommonPrefixLength(previousText, normalizedText);
            var isPureAppend = commonPrefixLength == previousText.Length
                && normalizedText.Length >= previousText.Length;
            _lastText = normalizedText;

            if (_pageContentStart >= normalizedText.Length
                || commonPrefixLength < _pageContentStart)
            {
                _pageStart = FindRevisionPageStart(normalizedText, commonPrefixLength);
                _pageContentStart = _pageStart;
                _pageStartedAt = receivedAt;
                RebuildCurrentPage(fitsAvailableSpace);
                pageTimingRestarted = true;
            }
            else if (commonPrefixLength < _pageEnd)
            {
                // stash 修订了当前页时重新计时，确保修订后的文字也有可读的驻留时间。
                _pageStartedAt = receivedAt;
                RebuildCurrentPage(fitsAvailableSpace);
                pageTimingRestarted = true;
            }
            else if (!previousPageHadPendingText)
            {
                // 实时尾部尽量填满两行；纯追加时不得因新出现的断句点而向前回缩。
                var previousPageEnd = _pageEnd;
                RebuildCurrentPage(fitsAvailableSpace);
                if (isPureAppend && _pageEnd < previousPageEnd)
                {
                    _pageEnd = previousPageEnd;
                }
            }
        }

        var presentation = CreateCurrentPresentation();
        RefreshPageStability(
            receivedAt,
            pageTimingRestarted
                || !string.Equals(
                    previousPresentation.Text,
                    presentation.Text,
                    StringComparison.Ordinal));
        return presentation;
    }

    public bool TryAdvance(
        DateTimeOffset now,
        TimeSpan pageDisplayDuration,
        TimeSpan minimumStableDuration,
        Func<string, bool> fitsAvailableSpace,
        Func<string, int>? findCarryoverStart,
        out SubtitlePagePresentation presentation)
    {
        ArgumentNullException.ThrowIfNull(fitsAvailableSpace);
        if (pageDisplayDuration < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(pageDisplayDuration));
        }

        if (minimumStableDuration < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(minimumStableDuration));
        }

        if (!CanAdvance(now, pageDisplayDuration, minimumStableDuration))
        {
            presentation = CreateCurrentPresentation();
            return false;
        }

        AdvanceCore(now, fitsAvailableSpace, findCarryoverStart);
        presentation = CreateCurrentPresentation();
        return true;
    }

    public void Reset()
    {
        _lastText = string.Empty;
        _pageStart = 0;
        _pageContentStart = 0;
        _pageEnd = 0;
        _stableTextLength = 0;
        _predictedStableTextLength = 0;
        _maximumVisibleTextLength = 0;
        _pageStartedAt = default;
        _pageFullyStableAt = null;
    }

    private bool CanAdvance(
        DateTimeOffset now,
        TimeSpan pageDisplayDuration,
        TimeSpan minimumStableDuration)
    {
        // stash 可能被后续事件改写；当前页全部进入稳定前缀后才能前进，避免回退重播。
        return HasPendingText
            && _pageEnd <= _stableTextLength
            && _pageFullyStableAt is { } pageFullyStableAt
            && now - _pageStartedAt >= pageDisplayDuration
            && now - pageFullyStableAt >= minimumStableDuration;
    }

    private void AdvanceCore(
        DateTimeOffset now,
        Func<string, bool> fitsAvailableSpace,
        Func<string, int>? findCarryoverStart)
    {
        var previousPageEnd = _pageEnd;
        var nextContentStart = FindNextContentStart(_lastText, previousPageEnd);
        var nextPageStart = findCarryoverStart is null
            ? nextContentStart
            : GetCarryoverStart(
                findCarryoverStart,
                previousPageEnd,
                nextContentStart);
        _pageStart = nextPageStart;
        _pageContentStart = nextContentStart;
        _pageStartedAt = now;
        RebuildCurrentPage(fitsAvailableSpace);
        RefreshPageStability(now, visibleContentChanged: true);
    }

    private int GetCarryoverStart(
        Func<string, int> findCarryoverStart,
        int previousPageEnd,
        int nextContentStart)
    {
        var presentation = CreateCurrentPresentation();
        if (presentation.ContextTextLength > 0)
        {
            // 滚动页的新内容被强制放在第二行；下一页直接复用这一整行。
            return _pageContentStart;
        }

        var displayStart = Math.Clamp(
            findCarryoverStart(presentation.Text),
            0,
            presentation.Text.Length);
        var normalizedPageStart = NormalizeStartIndex(_lastText, _pageStart);
        var normalizedPageEnd = NormalizeEndIndex(
            _lastText,
            normalizedPageStart,
            previousPageEnd);
        var (visibleStart, visibleEnd) = GetVisibleRange(
            _lastText,
            normalizedPageStart,
            normalizedPageEnd);
        var leadingEllipsisLength = _pageContentStart <= _pageStart
            && ShouldPrefixEllipsis(_lastText, normalizedPageStart)
            ? 1
            : 0;
        var rawStart = visibleStart + Math.Max(0, displayStart - leadingEllipsisLength);
        rawStart = Math.Clamp(rawStart, visibleStart, visibleEnd);
        if (rawStart > visibleStart
            && rawStart < _lastText.Length
            && char.IsLowSurrogate(_lastText[rawStart]))
        {
            rawStart--;
        }

        rawStart = FindNextContentStart(_lastText, rawStart);
        return rawStart < previousPageEnd ? rawStart : nextContentStart;
    }

    private void RefreshPageStability(
        DateTimeOffset observedAt,
        bool visibleContentChanged)
    {
        if (_lastText.Length == 0 || _pageEnd > _stableTextLength)
        {
            _pageFullyStableAt = null;
            return;
        }

        if (visibleContentChanged || _pageFullyStableAt is null)
        {
            _pageFullyStableAt = observedAt;
        }
    }

    private void RebuildCurrentPage(Func<string, bool> fitsAvailableSpace)
    {
        _pageStart = FindNextContentStart(_lastText, _pageStart);
        _pageContentStart = Math.Clamp(
            _pageContentStart,
            _pageStart,
            _lastText.Length);
        _pageEnd = FindPageEnd(
            _lastText,
            _pageStart,
            _pageContentStart,
            suppressLeadingEllipsis: _pageContentStart > _pageStart,
            fitsAvailableSpace);
    }

    private static int FindPageEnd(
        string text,
        int startIndex,
        int contentStartIndex,
        bool suppressLeadingEllipsis,
        Func<string, bool> fitsAvailableSpace)
    {
        contentStartIndex = Math.Clamp(contentStartIndex, startIndex, text.Length);
        var maximumFittingEnd = FindMaximumFittingEnd(
            text,
            startIndex,
            contentStartIndex,
            suppressLeadingEllipsis,
            fitsAvailableSpace);
        if (maximumFittingEnd >= text.Length)
        {
            return text.Length;
        }

        if (maximumFittingEnd <= contentStartIndex)
        {
            return maximumFittingEnd;
        }

        var maximumNewContentDisplayUnits = SubtitleTextMetrics.CountDisplayUnits(
            text.AsSpan(
                contentStartIndex,
                maximumFittingEnd - contentStartIndex));
        if (maximumNewContentDisplayUnits <= 0)
        {
            return maximumFittingEnd;
        }

        var minimumBoundaryEnd = SubtitleTextMetrics.FindEndAtDisplayUnitLimit(
            text,
            contentStartIndex,
            maximumNewContentDisplayUnits * MinimumNaturalBoundaryFillRatio);
        var naturalEnd = FindNaturalBoundaryEnd(
            text,
            minimumBoundaryEnd,
            maximumFittingEnd);

        return naturalEnd >= 0 ? naturalEnd : maximumFittingEnd;
    }

    private static int FindNaturalBoundaryEnd(
        string text,
        int minimumEnd,
        int maximumEnd)
    {
        // 只在页面最后约一成容量内寻找断点，优先完整句，避免为了断句浪费第二行。
        var firstCandidateIndex = Math.Max(0, minimumEnd - 1);
        for (var index = maximumEnd - 1; index >= firstCandidateIndex; index--)
        {
            if (IsSentenceBoundary(text[index]))
            {
                return index + 1;
            }
        }

        for (var index = maximumEnd - 1; index >= firstCandidateIndex; index--)
        {
            if (!IsSubtitleBoundary(text[index]) && !char.IsWhiteSpace(text[index]))
            {
                continue;
            }

            return index + 1;
        }

        return -1;
    }

    private static int FindMaximumFittingEnd(
        string text,
        int startIndex,
        int contentStartIndex,
        bool suppressLeadingEllipsis,
        Func<string, bool> fitsAvailableSpace)
    {
        var low = startIndex + 1;
        var high = text.Length;
        var maximumFittingEnd = NormalizeEndIndex(text, startIndex, low);
        while (low <= high)
        {
            var middle = low + ((high - low) / 2);
            var candidateEnd = NormalizeEndIndex(text, startIndex, middle);
            if (fitsAvailableSpace(CreateDisplayText(
                    text,
                    startIndex,
                    candidateEnd,
                    contentStartIndex,
                    suppressLeadingEllipsis)))
            {
                maximumFittingEnd = candidateEnd;
                low = middle + 1;
            }
            else
            {
                high = middle - 1;
            }
        }

        return maximumFittingEnd;
    }

    private SubtitlePagePresentation CreateCurrentPresentation()
    {
        if (_lastText.Length == 0 || _maximumVisibleTextLength <= _pageStart)
        {
            return SubtitlePagePresentation.Empty;
        }

        var startIndex = NormalizeStartIndex(_lastText, _pageStart);
        var endIndex = NormalizeEndIndex(
            _lastText,
            startIndex,
            Math.Min(_pageEnd, _maximumVisibleTextLength));
        var (visibleStart, visibleEnd) = GetVisibleRange(_lastText, startIndex, endIndex);
        var hasLeadingEllipsis = _pageContentStart <= _pageStart
            && ShouldPrefixEllipsis(_lastText, startIndex);
        var visibleText = _lastText[visibleStart..visibleEnd];
        var displayText = hasLeadingEllipsis ? $"…{visibleText}" : visibleText;
        var stableEnd = Math.Clamp(_stableTextLength, visibleStart, visibleEnd);
        if (stableEnd > visibleStart
            && stableEnd < visibleEnd
            && char.IsHighSurrogate(_lastText[stableEnd - 1]))
        {
            stableEnd--;
        }

        var stableDisplayLength = stableEnd - visibleStart + (hasLeadingEllipsis ? 1 : 0);
        var predictedStableEnd = Math.Clamp(
            _predictedStableTextLength,
            stableEnd,
            visibleEnd);
        if (predictedStableEnd > stableEnd
            && predictedStableEnd < visibleEnd
            && char.IsHighSurrogate(_lastText[predictedStableEnd - 1]))
        {
            predictedStableEnd--;
        }

        var predictedStableDisplayLength = predictedStableEnd - visibleStart
            + (hasLeadingEllipsis ? 1 : 0);
        var contextEnd = Math.Clamp(_pageContentStart, visibleStart, visibleEnd);
        if (contextEnd > visibleStart
            && contextEnd < visibleEnd
            && char.IsHighSurrogate(_lastText[contextEnd - 1]))
        {
            contextEnd--;
        }

        var hasContext = contextEnd > visibleStart;
        var contextDisplayLength = contextEnd - visibleStart
            + (hasContext && hasLeadingEllipsis ? 1 : 0);
        return new SubtitlePagePresentation(
            displayText,
            Math.Clamp(contextDisplayLength, 0, displayText.Length),
            Math.Clamp(stableDisplayLength, 0, displayText.Length),
            Math.Clamp(predictedStableDisplayLength, 0, displayText.Length),
            _pageStart > 0);
    }

    private static string CreateDisplayText(
        string text,
        int startIndex,
        int endIndex,
        int contentStartIndex,
        bool suppressLeadingEllipsis)
    {
        startIndex = NormalizeStartIndex(text, startIndex);
        endIndex = NormalizeEndIndex(text, startIndex, endIndex);
        var (visibleStart, visibleEnd) = GetVisibleRange(text, startIndex, endIndex);
        contentStartIndex = Math.Clamp(contentStartIndex, visibleStart, visibleEnd);
        if (contentStartIndex > visibleStart && contentStartIndex < visibleEnd)
        {
            var contextText = text[visibleStart..contentStartIndex].TrimEnd();
            var contentText = text[contentStartIndex..visibleEnd].TrimStart();
            if (contextText.Length > 0 && contentText.Length > 0)
            {
                return $"{contextText}\n{contentText}";
            }
        }

        var visibleText = text[visibleStart..visibleEnd];

        return !suppressLeadingEllipsis && ShouldPrefixEllipsis(text, startIndex)
            ? $"…{visibleText}"
            : visibleText;
    }

    private static (int Start, int End) GetVisibleRange(
        string text,
        int startIndex,
        int endIndex)
    {
        while (startIndex < endIndex && char.IsWhiteSpace(text[startIndex]))
        {
            startIndex++;
        }

        while (endIndex > startIndex && char.IsWhiteSpace(text[endIndex - 1]))
        {
            endIndex--;
        }

        return (startIndex, endIndex);
    }

    private static bool ShouldPrefixEllipsis(string text, int startIndex)
    {
        var previousIndex = startIndex - 1;
        return previousIndex >= 0
            && !char.IsWhiteSpace(text[previousIndex])
            && !IsSubtitleBoundary(text[previousIndex]);
    }

    private static int FindRevisionPageStart(string text, int commonPrefixLength)
    {
        var searchIndex = Math.Min(commonPrefixLength, text.Length);
        while (searchIndex > 0)
        {
            if (IsSubtitleBoundary(text[searchIndex - 1])
                || char.IsWhiteSpace(text[searchIndex - 1]))
            {
                var candidate = FindNextContentStart(text, searchIndex);
                if (candidate < text.Length)
                {
                    return candidate;
                }
            }

            searchIndex--;
        }

        return 0;
    }

    private static int FindNextContentStart(string text, int startIndex)
    {
        startIndex = Math.Clamp(startIndex, 0, text.Length);
        while (startIndex < text.Length && char.IsWhiteSpace(text[startIndex]))
        {
            startIndex++;
        }

        return startIndex;
    }

    private static int NormalizeStartIndex(string text, int startIndex)
    {
        startIndex = Math.Clamp(startIndex, 0, text.Length - 1);
        if (startIndex > 0 && char.IsLowSurrogate(text[startIndex]))
        {
            startIndex--;
        }

        return startIndex;
    }

    private static int NormalizeEndIndex(string text, int startIndex, int endIndex)
    {
        endIndex = Math.Clamp(endIndex, startIndex + 1, text.Length);
        if (endIndex < text.Length && char.IsLowSurrogate(text[endIndex]))
        {
            endIndex++;
        }

        return Math.Min(endIndex, text.Length);
    }

    private static int GetCommonPrefixLength(string left, string right)
    {
        var length = Math.Min(left.Length, right.Length);
        var index = 0;
        while (index < length && left[index] == right[index])
        {
            index++;
        }

        if (index > 0
            && index < left.Length
            && index < right.Length
            && char.IsHighSurrogate(left[index - 1]))
        {
            index--;
        }

        return index;
    }

    private static bool IsSentenceBoundary(char value)
    {
        return value is '。' or '！' or '？' or '.' or '!' or '?';
    }

    private static bool IsSubtitleBoundary(char value)
    {
        return value is '，' or '。' or '！' or '？' or '；' or '：'
            or ',' or '.' or '!' or '?' or ';' or ':' or '\n';
    }
}
