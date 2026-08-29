using System.Buffers;
using System.Globalization;
using System.Text;

namespace LingoCaption.Services;

/// <summary>提供与语言无关的字幕阅读量估算。</summary>
internal static class SubtitleTextMetrics
{
    public static int CountReadingUnits(string text)
    {
        return CountReadingUnits(text.AsSpan());
    }

    public static int CountReadingUnits(ReadOnlySpan<char> text)
    {
        var count = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            var category = Rune.GetUnicodeCategory(rune);
            if (category is UnicodeCategory.Control
                or UnicodeCategory.Format
                or UnicodeCategory.LineSeparator
                or UnicodeCategory.ParagraphSeparator
                or UnicodeCategory.SpaceSeparator
                or UnicodeCategory.NonSpacingMark
                or UnicodeCategory.SpacingCombiningMark
                or UnicodeCategory.EnclosingMark
                or UnicodeCategory.ConnectorPunctuation
                or UnicodeCategory.DashPunctuation
                or UnicodeCategory.OpenPunctuation
                or UnicodeCategory.ClosePunctuation
                or UnicodeCategory.InitialQuotePunctuation
                or UnicodeCategory.FinalQuotePunctuation
                or UnicodeCategory.OtherPunctuation)
            {
                continue;
            }

            count++;
        }

        return count;
    }

    public static double CountDisplayUnits(ReadOnlySpan<char> text)
    {
        var count = 0.0;
        foreach (var rune in text.EnumerateRunes())
        {
            count += GetDisplayUnitWidth(rune);
        }

        return count;
    }

    public static int FindEndAtDisplayUnitLimit(
        string text,
        int startIndex,
        double maximumDisplayUnits)
    {
        startIndex = Math.Clamp(startIndex, 0, text.Length);
        var index = startIndex;
        var displayUnits = 0.0;
        while (index < text.Length)
        {
            var status = Rune.DecodeFromUtf16(
                text.AsSpan(index),
                out var rune,
                out var consumedCharacters);
            if (status != OperationStatus.Done)
            {
                rune = Rune.ReplacementChar;
                consumedCharacters = 1;
            }

            var nextDisplayUnits = displayUnits + GetDisplayUnitWidth(rune);
            if (nextDisplayUnits > maximumDisplayUnits && index > startIndex)
            {
                break;
            }

            displayUnits = nextDisplayUnits;
            index += consumedCharacters;
        }

        return index;
    }

    private static double GetDisplayUnitWidth(Rune rune)
    {
        var category = Rune.GetUnicodeCategory(rune);
        if (category is UnicodeCategory.Control
            or UnicodeCategory.Format
            or UnicodeCategory.NonSpacingMark
            or UnicodeCategory.SpacingCombiningMark
            or UnicodeCategory.EnclosingMark)
        {
            return 0;
        }

        if (Rune.IsWhiteSpace(rune))
        {
            return 0.35;
        }

        if (category is UnicodeCategory.ConnectorPunctuation
            or UnicodeCategory.DashPunctuation
            or UnicodeCategory.OpenPunctuation
            or UnicodeCategory.ClosePunctuation
            or UnicodeCategory.InitialQuotePunctuation
            or UnicodeCategory.FinalQuotePunctuation
            or UnicodeCategory.OtherPunctuation)
        {
            return rune.Value <= 0x7f ? 0.35 : 1;
        }

        // 拉丁字符通常约为全角中日韩字符的一半宽度；其他文字采用折中值。
        if (rune.Value <= 0x024f)
        {
            return 0.55;
        }

        return rune.Value is >= 0x2e80 and <= 0x9fff
            or >= 0xac00 and <= 0xd7af
            or >= 0xf900 and <= 0xfaff
            or >= 0xff01 and <= 0xff60
            ? 1
            : 0.75;
    }
}
