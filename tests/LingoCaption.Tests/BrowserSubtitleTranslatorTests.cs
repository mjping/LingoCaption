using LingoCaption.BrowserProtocol;
using LingoCaption.Models;
using LingoCaption.Services;

namespace LingoCaption.Tests;

public sealed class BrowserSubtitleTranslatorTests
{
    private static TranslationSessionOptions Options => new(TranslationSessionOptions.SessionMode.Translation, "en", "zh", true);
    private static BrowserCue Cue(string id, string text, double start = 0, double end = 4) => new(id, 0, text, start, end);

    [Fact]
    public async Task Prefetch_IsBoundedAndDoesNotDisplayFutureCues()
    {
        var text = new TestTextTranslator();
        var clock = new BrowserTestClock();
        await using var renderer = new BrowserSubtitleTranslator(text, Options, clock);
        renderer.Update(TestBrowserSource.Snapshot(0, Enumerable.Range(1, 30).Select(i => Cue(i.ToString(), $"text {i}", i, i + .5)).ToArray()));
        var frame = renderer.Tick();
        Assert.Empty(frame.PrimaryText);
        Assert.Equal(2, text.Calls.Count);
        for (var i = 0; i < 10; i++) renderer.Tick();
        Assert.Equal(12, text.Calls.Count);
        Assert.Equal(0, renderer.Displayed);
    }

    [Fact]
    public async Task NewCurrentCue_PreemptsPrefetchWithoutExceedingConcurrencyLimit()
    {
        var cancellations = new Dictionary<string, CancellationToken>();
        var text = new TestTextTranslator { Handler = async (value, token) =>
        {
            cancellations[value] = token;
            if (value == "current") return "当前译文";
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return value;
        } };
        await using var renderer = new BrowserSubtitleTranslator(text, Options, new BrowserTestClock());
        var future = new[] { Cue("a", "future a", 5, 8), Cue("b", "future b", 9, 12) };
        renderer.Update(TestBrowserSource.Snapshot(0, future)); renderer.Tick();
        renderer.Update(TestBrowserSource.Snapshot(0, [Cue("current", "current"), .. future]) with { Sequence = 2 });
        renderer.Tick();
        Assert.True(cancellations["future b"].IsCancellationRequested);
        for (var i = 0; i < 20 && !text.Calls.Contains("current"); i++) { await Task.Delay(10); renderer.Tick(); }
        Assert.Equal("current", text.Calls[2]);
    }

    [Fact]
    public async Task Seek_CancelsPendingAndRejectsLateResults()
    {
        var pending = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var text = new TestTextTranslator { Handler = (s, _) => s == "old" ? pending.Task : Task.FromResult("new translation") };
        await using var renderer = new BrowserSubtitleTranslator(text, Options, new BrowserTestClock());
        renderer.Update(TestBrowserSource.Snapshot(0, Cue("old", "old")));
        renderer.Tick();
        renderer.Update(TestBrowserSource.Snapshot(20, Cue("new", "new", 20, 25)) with { TimelineVersion = 1, Sequence = 2 });
        renderer.Tick();
        pending.SetResult("late old translation");
        await Task.Delay(10);
        var frame = renderer.Tick();
        Assert.DoesNotContain("old", frame.PrimaryText);
        Assert.Equal("new translation", frame.PrimaryText);
    }

    [Fact]
    public async Task PauseAndPlaybackRate_UseMediaTimeAndExpireExactly()
    {
        var clock = new BrowserTestClock();
        await using var renderer = new BrowserSubtitleTranslator(new TestTextTranslator(), Options, clock);
        var snapshot = TestBrowserSource.Snapshot(1, Cue("a", "hello")) with { Paused = true };
        renderer.Update(snapshot);
        renderer.Tick(); clock.Advance(30);
        Assert.Equal(1, renderer.Tick().Position);
        renderer.Update(snapshot with { Paused = false, PlaybackRate = 2, Sequence = 2 });
        clock.Advance(1);
        Assert.Equal(3, renderer.Tick().Position);
        clock.Advance(.5);
        Assert.Empty(renderer.Tick().PrimaryText);
    }

    [Fact]
    public async Task BackwardSeek_ReusesCacheWithoutNewRequest()
    {
        var text = new TestTextTranslator();
        await using var renderer = new BrowserSubtitleTranslator(text, Options, new BrowserTestClock());
        var first = TestBrowserSource.Snapshot(0, Cue("a", "hello"));
        renderer.Update(first); renderer.Tick(); renderer.Tick();
        renderer.Update(first with { Position = 8, TimelineVersion = 1, Sequence = 2 }); renderer.Tick();
        renderer.Update(first with { TimelineVersion = 2, Sequence = 3 });
        Assert.Equal("译：hello", renderer.Tick().PrimaryText);
        Assert.Single(text.Calls);
        Assert.Equal(1, renderer.CacheHits);
    }

    [Fact]
    public async Task TrackAndMediaChanges_DoNotReuseWrongTranslation()
    {
        var text = new TestTextTranslator();
        await using var renderer = new BrowserSubtitleTranslator(text, Options, new BrowserTestClock());
        var snapshot = TestBrowserSource.Snapshot(0, Cue("a", "hello"));
        renderer.Update(snapshot); renderer.Tick(); renderer.Tick();
        renderer.Update(snapshot with { TrackId = "different", Sequence = 2 }); renderer.Tick(); renderer.Tick();
        renderer.Update(snapshot with { MediaId = "next", Sequence = 3 }); renderer.Tick();
        Assert.Equal(3, text.Calls.Count);
    }

    [Theory]
    [InlineData("zh-CN", TranslationSessionOptions.SessionMode.Translation)]
    [InlineData("en", TranslationSessionOptions.SessionMode.Caption)]
    public async Task MatchingTargetOrCaptionMode_DoesNotCallCloud(string language, TranslationSessionOptions.SessionMode mode)
    {
        var text = new TestTextTranslator();
        await using var renderer = new BrowserSubtitleTranslator(text, new(mode, "en", "zh", true), new BrowserTestClock());
        renderer.Update(TestBrowserSource.Snapshot(0, Cue("a", "字幕")) with { Language = language });
        Assert.Equal("字幕", renderer.Tick().PrimaryText);
        Assert.Empty(text.Calls);
    }

    [Fact]
    public async Task DomDisappearance_ClearsImmediatelyEvenWithPendingTranslation()
    {
        var pending = new TaskCompletionSource<string>();
        var text = new TestTextTranslator { Handler = (_, token) => pending.Task.WaitAsync(token) };
        await using var renderer = new BrowserSubtitleTranslator(text, Options, new BrowserTestClock());
        renderer.Update(TestBrowserSource.Snapshot(0, Cue("dom", "hello", 0, 86400)) with { LiveDom = true });
        renderer.Tick();
        renderer.Update(TestBrowserSource.Snapshot(1) with { LiveDom = true, Sequence = 2 });
        Assert.Empty(renderer.Tick().PrimaryText);
    }

    [Fact]
    public async Task AuthenticationFailure_IsNotConvertedToAValidSubtitle()
    {
        var text = new TestTextTranslator { Handler = (_, _) => Task.FromException<string>(new UnauthorizedAccessException()) };
        await using var renderer = new BrowserSubtitleTranslator(text, Options, new BrowserTestClock());
        renderer.Update(TestBrowserSource.Snapshot(0, Cue("a", "hello"))); renderer.Tick();
        Assert.Throws<UnauthorizedAccessException>(() => renderer.Tick());
    }

    [Fact]
    public async Task DiagnosticCounts_RequireActualPresentationAcknowledgment()
    {
        await using var renderer = new BrowserSubtitleTranslator(new TestTextTranslator(), Options, new BrowserTestClock());
        renderer.Update(TestBrowserSource.Snapshot(0, Cue("a", "hello")));
        renderer.Tick(); var frame = renderer.Tick();
        Assert.Equal(0, renderer.Displayed);
        renderer.AcknowledgePresentation(frame); renderer.AcknowledgePresentation(frame);
        Assert.Equal(1, renderer.Displayed); Assert.Equal(1, renderer.OnTime);
    }

    [Fact]
    public void TimedHistory_OnlyContainsPresentedFramesAndDeduplicatesRewinds()
    {
        var history = new SubtitleHistory();
        var frame = new TimedSubtitleFrame(1, "media", "cue", "译文", "original", 0, 0, 3, true);
        history.UpdateTimed(frame); history.UpdateTimed(frame with { Generation = 2 });
        Assert.Equal("原文：original" + Environment.NewLine + "译文：译文", history.CreateCopyText());
        history.Clear(); Assert.False(history.HasCopyableSubtitles);
    }
}
