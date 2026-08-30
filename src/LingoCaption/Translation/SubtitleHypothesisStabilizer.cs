using System.Globalization;

namespace LingoCaption.Translation;

/// <summary>根据一段时间内连续出现的完整假设，估计尚未被服务端确认的稳定前缀。</summary>
internal sealed class SubtitleHypothesisStabilizer
{
    private static readonly TimeSpan MinimumAgreementDuration =
        TimeSpan.FromMilliseconds(180);

    private readonly List<HypothesisObservation> _history = [];
    private readonly TimeProvider _timeProvider;

    public SubtitleHypothesisStabilizer()
        : this(TimeProvider.System)
    {
    }

    internal SubtitleHypothesisStabilizer(TimeProvider timeProvider)
    {
        _timeProvider = timeProvider;
    }

    public int Observe(string hypothesis, int confirmedPrefixLength)
    {
        ArgumentNullException.ThrowIfNull(hypothesis);

        var observedAt = _timeProvider.GetTimestamp();
        var confirmedLength = Math.Clamp(confirmedPrefixLength, 0, hypothesis.Length);
        _history.Add(new HypothesisObservation(hypothesis, observedAt));
        TrimHistory(observedAt);

        if (_history.Count < 2
            || _timeProvider.GetElapsedTime(_history[0].ObservedAt, observedAt)
                < MinimumAgreementDuration)
        {
            return confirmedLength;
        }

        var commonPrefixLength = hypothesis.Length;
        foreach (var observation in _history)
        {
            commonPrefixLength = Math.Min(
                commonPrefixLength,
                GetCommonPrefixLength(hypothesis, observation.Text));
        }

        var predictedLength = FindSafePredictionBoundary(hypothesis, commonPrefixLength);
        return Math.Max(confirmedLength, predictedLength);
    }

    public void Reset()
    {
        _history.Clear();
    }

    private void TrimHistory(long observedAt)
    {
        // 保留刚好覆盖观察窗口的一个基准快照以及此后的全部修订。
        while (_history.Count > 2
               && _timeProvider.GetElapsedTime(_history[1].ObservedAt, observedAt)
                   >= MinimumAgreementDuration)
        {
            _history.RemoveAt(0);
        }
    }

    private static int FindSafePredictionBoundary(string text, int prefixLength)
    {
        prefixLength = Math.Clamp(prefixLength, 0, text.Length);
        if (prefixLength == 0)
        {
            return 0;
        }

        var textElementStarts = StringInfo.ParseCombiningCharacters(text);
        int boundaryElementIndex;
        if (prefixLength == text.Length)
        {
            boundaryElementIndex = textElementStarts.Length;
        }
        else
        {
            boundaryElementIndex = Array.BinarySearch(textElementStarts, prefixLength);
            if (boundaryElementIndex < 0)
            {
                var insertionIndex = ~boundaryElementIndex;
                boundaryElementIndex = Math.Max(0, insertionIndex - 1);
                prefixLength = textElementStarts[boundaryElementIndex];
            }
        }

        if (prefixLength == 0)
        {
            return 0;
        }

        var previousIsWord = IsWhitespaceDelimitedWordElement(
            text,
            textElementStarts[boundaryElementIndex - 1]);
        var nextIsWord = prefixLength < text.Length
            && IsWhitespaceDelimitedWordElement(text, prefixLength);
        if (!previousIsWord || (prefixLength < text.Length && !nextIsWord))
        {
            return prefixLength;
        }

        // 不把仍可能继续增长的拉丁、斯拉夫、阿拉伯等单词截成半个词。
        while (boundaryElementIndex > 0
               && IsWhitespaceDelimitedWordElement(
                   text,
                   textElementStarts[boundaryElementIndex - 1]))
        {
            boundaryElementIndex--;
        }

        return boundaryElementIndex < textElementStarts.Length
            ? textElementStarts[boundaryElementIndex]
            : prefixLength;
    }

    private static bool IsWhitespaceDelimitedWordElement(string text, int startIndex)
    {
        var value = text[startIndex];
        if (value is '\'' or '\u2019' or '-' or '\u2010')
        {
            return true;
        }

        return char.IsLetterOrDigit(value) && !IsCompactScriptCharacter(value);
    }

    private static bool IsCompactScriptCharacter(char value)
    {
        return value is >= '\u3040' and <= '\u30ff'
            or >= '\u3400' and <= '\u9fff'
            or >= '\uac00' and <= '\ud7af'
            or >= '\u0e00' and <= '\u0e7f';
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

    private readonly record struct HypothesisObservation(string Text, long ObservedAt);
}
