using LingoCaption.Services;

namespace LingoCaption.Tests;

public sealed class SubtitleTextPaginatorTests
{
    [Fact]
    public void StableText_AdvancesThroughEveryPageInOrder()
    {
        var paginator = new SubtitleTextPaginator();
        var startedAt = new DateTimeOffset(2026, 8, 30, 8, 0, 0, TimeSpan.Zero);
        var firstPage = paginator.Update(
            "abcde fghij",
            stableTextLength: 11,
            predictedStableTextLength: 11,
            maximumVisibleTextLength: 11,
            startedAt,
            text => text.Length <= 6);

        Assert.Equal("abcde", firstPage.Text);
        Assert.True(paginator.HasPendingText);

        var advanced = paginator.TryAdvance(
            startedAt + TimeSpan.FromSeconds(1),
            pageDisplayDuration: TimeSpan.FromMilliseconds(500),
            minimumStableDuration: TimeSpan.FromMilliseconds(400),
            text => text.Length <= 6,
            findCarryoverStart: null,
            out var secondPage);

        Assert.True(advanced);
        Assert.Equal("fghij", secondPage.Text);
        Assert.True(secondPage.IsContinuation);
        Assert.False(paginator.HasPendingText);
    }

    [Fact]
    public void UnstablePage_DoesNotAdvanceEvenAfterDisplayDuration()
    {
        var paginator = new SubtitleTextPaginator();
        var startedAt = new DateTimeOffset(2026, 8, 30, 8, 0, 0, TimeSpan.Zero);
        paginator.Update(
            "abcdefghij",
            stableTextLength: 3,
            predictedStableTextLength: 5,
            maximumVisibleTextLength: 10,
            startedAt,
            text => text.Length <= 5);

        var advanced = paginator.TryAdvance(
            startedAt + TimeSpan.FromSeconds(10),
            pageDisplayDuration: TimeSpan.Zero,
            minimumStableDuration: TimeSpan.Zero,
            text => text.Length <= 5,
            findCarryoverStart: null,
            out var presentation);

        Assert.False(advanced);
        Assert.Equal("abcde", presentation.Text);
    }

    [Fact]
    public void RevisionBeforeCurrentPage_RewindsToReadableBoundary()
    {
        var paginator = new SubtitleTextPaginator();
        var startedAt = new DateTimeOffset(2026, 8, 30, 8, 0, 0, TimeSpan.Zero);
        paginator.Update(
            "first sentence second",
            stableTextLength: 21,
            predictedStableTextLength: 21,
            maximumVisibleTextLength: 21,
            startedAt,
            text => text.Length <= 14);
        paginator.TryAdvance(
            startedAt + TimeSpan.FromSeconds(1),
            TimeSpan.Zero,
            TimeSpan.Zero,
            text => text.Length <= 14,
            findCarryoverStart: null,
            out _);

        var revised = paginator.Update(
            "first revised second",
            stableTextLength: 20,
            predictedStableTextLength: 20,
            maximumVisibleTextLength: 20,
            startedAt + TimeSpan.FromSeconds(2),
            text => text.Length <= 14);

        Assert.Contains("revised", revised.Text, StringComparison.Ordinal);
    }
}
