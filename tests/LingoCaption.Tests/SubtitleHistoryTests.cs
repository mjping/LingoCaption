using LingoCaption.Models;
using LingoCaption.Services;

namespace LingoCaption.Tests;

public sealed class SubtitleHistoryTests
{
    [Fact]
    public void Update_MakesSubtitleAvailableToCopySynchronously()
    {
        var history = new SubtitleHistory();

        history.Update(CreateUpdate(1, "刚刚收到的字幕", isFinal: false));

        Assert.Equal("刚刚收到的字幕", history.CreateCopyText());
    }

    [Fact]
    public void CreateCopyText_IncludesSkippedAndNonFinalSegmentsInSequenceOrder()
    {
        var history = new SubtitleHistory();
        history.Update(CreateUpdate(10, "第十句", isFinal: true));
        history.Update(CreateUpdate(11, "第十一句", isFinal: true));
        history.Update(CreateUpdate(12, "第十二句", isFinal: true));
        history.Update(CreateUpdate(13, "第十三句", isFinal: true));
        history.Update(CreateUpdate(14, "第十四句（临时）", isFinal: false));

        var text = history.CreateCopyText();

        Assert.Equal(
            string.Join(
                $"{Environment.NewLine}{Environment.NewLine}",
                "第十句",
                "第十一句",
                "第十二句",
                "第十三句",
                "第十四句（临时）"),
            text);
    }

    [Fact]
    public void LateFinal_ReplacesOlderSnapshotWithoutDroppingOtherSegments()
    {
        var history = new SubtitleHistory();
        history.Update(CreateUpdate(1, "第一句临时结果", isFinal: false));
        history.Update(CreateUpdate(2, "第二句", isFinal: true));
        history.Update(CreateUpdate(1, "第一句最终结果", isFinal: true));

        var text = history.CreateCopyText();

        Assert.Equal(
            $"第一句最终结果{Environment.NewLine}{Environment.NewLine}第二句",
            text);
    }

    private static SubtitleUpdate CreateUpdate(long sequence, string text, bool isFinal)
    {
        return new SubtitleUpdate(
            text,
            string.Empty,
            isFinal,
            DateTimeOffset.Now,
            $"segment-{sequence}",
            sequence);
    }
}
