using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using LingoCaption.Services;

namespace LingoCaption;

public partial class OverlayWindow
{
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

}
