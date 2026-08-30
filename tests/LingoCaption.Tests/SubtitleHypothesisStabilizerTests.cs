using LingoCaption.Translation;

namespace LingoCaption.Tests;

public sealed class SubtitleHypothesisStabilizerTests
{
    [Fact]
    public void Observe_PromotesOnlyCompleteWhitespaceDelimitedWords()
    {
        var timeProvider = new ManualTimeProvider();
        var stabilizer = new SubtitleHypothesisStabilizer(timeProvider);

        Assert.Equal(0, stabilizer.Observe("hello wor", 0));
        timeProvider.Advance(TimeSpan.FromMilliseconds(100));
        Assert.Equal(0, stabilizer.Observe("hello worl", 0));
        timeProvider.Advance(TimeSpan.FromMilliseconds(100));

        Assert.Equal("hello ".Length, stabilizer.Observe("hello world", 0));
    }

    [Fact]
    public void Observe_CanPromoteStableCompactScriptCharacters()
    {
        var timeProvider = new ManualTimeProvider();
        var stabilizer = new SubtitleHypothesisStabilizer(timeProvider);

        Assert.Equal(0, stabilizer.Observe("你好世", 0));
        timeProvider.Advance(TimeSpan.FromMilliseconds(200));

        Assert.Equal("你好世".Length, stabilizer.Observe("你好世界", 0));
    }

    [Fact]
    public void Observe_NeverMovesBehindProviderConfirmedPrefix()
    {
        var stabilizer = new SubtitleHypothesisStabilizer(new ManualTimeProvider());

        Assert.Equal(5, stabilizer.Observe("hello world", 5));
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        private long _timestamp;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp()
        {
            return _timestamp;
        }

        public void Advance(TimeSpan duration)
        {
            _timestamp += duration.Ticks;
        }
    }
}
