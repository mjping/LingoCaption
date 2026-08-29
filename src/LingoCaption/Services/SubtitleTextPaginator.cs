namespace LingoCaption.Services;

/// <summary>将持续增长的语音段文本滚动为适合字幕窗口显示的短页。</summary>
internal sealed class SubtitleTextPaginator
{
    private const int BoundaryLookahead = 24;
    private const int OverflowAdvanceBuffer = 8;
    private const int MinimumVisibleTailLength = 12;
    private const int MinimumTimedPageLength = 24;
    private static readonly TimeSpan MaximumPageDuration = TimeSpan.FromSeconds(5);

    private string _lastText = string.Empty;
    private int _startIndex;
    private DateTimeOffset _pageStartedAt;

    public string Update(
        string text,
        DateTimeOffset receivedAt,
        Func<string, bool> fitsAvailableSpace)
    {
        ArgumentNullException.ThrowIfNull(fitsAvailableSpace);

        var normalizedText = text.Trim();
        if (normalizedText.Length == 0)
        {
            Reset();
            return string.Empty;
        }

        var isFirstUpdate = _lastText.Length == 0;
        var continuesPreviousText = isFirstUpdate
            || normalizedText.StartsWith(_lastText, StringComparison.Ordinal);
        var hasNewText = normalizedText.Length > _lastText.Length;
        if (isFirstUpdate || !continuesPreviousText || _startIndex >= normalizedText.Length)
        {
            _startIndex = 0;
            _pageStartedAt = receivedAt;
        }

        _lastText = normalizedText;
        var displayText = CreateDisplayText(normalizedText, _startIndex);
        if (!fitsAvailableSpace(displayText))
        {
            _startIndex = FindOverflowStart(
                normalizedText,
                _startIndex,
                fitsAvailableSpace);
            _pageStartedAt = receivedAt;
        }
        else if (hasNewText
                 && receivedAt - _pageStartedAt >= MaximumPageDuration
                 && TryFindTimedPageStart(normalizedText, _startIndex, out var timedPageStart))
        {
            _startIndex = timedPageStart;
            _pageStartedAt = receivedAt;
        }

        return CreateDisplayText(normalizedText, _startIndex);
    }

    public void Reset()
    {
        _lastText = string.Empty;
        _startIndex = 0;
        _pageStartedAt = default;
    }

    private static int FindOverflowStart(
        string text,
        int currentStart,
        Func<string, bool> fitsAvailableSpace)
    {
        var low = Math.Min(currentStart + 1, text.Length - 1);
        var high = text.Length - 1;
        var firstFittingStart = high;
        while (low <= high)
        {
            var middle = low + ((high - low) / 2);
            if (fitsAvailableSpace(CreateDisplayText(text, middle)))
            {
                firstFittingStart = middle;
                high = middle - 1;
            }
            else
            {
                low = middle + 1;
            }
        }

        var naturalStart = FindBoundaryAfter(text, firstFittingStart);
        if (naturalStart > firstFittingStart)
        {
            return NormalizeStartIndex(text, naturalStart);
        }

        // 多向前滚动几个字符，为后续流式文字留出空间，避免每新增一个字就跳动一次。
        var latestBufferedStart = text.Length - MinimumVisibleTailLength;
        if (latestBufferedStart > firstFittingStart)
        {
            firstFittingStart = Math.Min(
                latestBufferedStart,
                firstFittingStart + OverflowAdvanceBuffer);
        }

        return NormalizeStartIndex(text, firstFittingStart);
    }

    private static int FindBoundaryAfter(string text, int minimumStart)
    {
        var searchEnd = Math.Min(
            text.Length - MinimumVisibleTailLength,
            minimumStart + BoundaryLookahead);
        for (var index = minimumStart; index < searchEnd; index++)
        {
            if (IsSubtitleBoundary(text[index]) || char.IsWhiteSpace(text[index]))
            {
                return index + 1;
            }
        }

        return minimumStart;
    }

    private static bool TryFindTimedPageStart(
        string text,
        int currentStart,
        out int nextStart)
    {
        var currentPageLength = text.Length - currentStart;
        if (currentPageLength < MinimumTimedPageLength)
        {
            nextStart = currentStart;
            return false;
        }

        var earliestStart = currentStart + MinimumVisibleTailLength;
        var latestStart = text.Length - MinimumVisibleTailLength;
        for (var index = latestStart - 1; index >= earliestStart; index--)
        {
            if (IsSentenceBoundary(text[index]))
            {
                nextStart = NormalizeStartIndex(text, index + 1);
                return true;
            }
        }

        for (var index = latestStart - 1; index >= earliestStart; index--)
        {
            if (IsSubtitleBoundary(text[index]) || char.IsWhiteSpace(text[index]))
            {
                nextStart = NormalizeStartIndex(text, index + 1);
                return true;
            }
        }

        nextStart = NormalizeStartIndex(text, currentStart + (currentPageLength / 2));
        return nextStart > currentStart;
    }

    private static string CreateDisplayText(string text, int startIndex)
    {
        startIndex = NormalizeStartIndex(text, startIndex);
        var visibleText = text[startIndex..].TrimStart();
        if (startIndex == 0 || IsSentenceBoundary(text[startIndex - 1]))
        {
            return visibleText;
        }

        return $"…{visibleText}";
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
