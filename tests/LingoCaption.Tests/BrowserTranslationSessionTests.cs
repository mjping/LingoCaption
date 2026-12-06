using LingoCaption.BrowserProtocol;
using LingoCaption.Models;
using LingoCaption.Services;

namespace LingoCaption.Tests;

public sealed class BrowserTranslationSessionTests
{
    private static TranslationSessionOptions Options(SubtitleInputMode mode = SubtitleInputMode.Auto)
        => new(TranslationSessionOptions.SessionMode.Translation, "en", "zh", true, inputMode: mode);

    [Fact]
    public async Task AvailableBrowser_NeverStartsAudio_AndIgnoresLateSpeechEvents()
    {
        var capture = new TestBrowserAudioCapture(); var speech = new TestBrowserSpeechService();
        var source = new TestBrowserSource { Latest = TestBrowserSource.Snapshot(0, new BrowserCue("a", 0, "hello", 0, 4)) };
        await using var controller = new TranslationSessionController(capture, speech, source, new TestTextTranslator());
        var shown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var speechEvents = 0;
        controller.TimedSubtitleUpdated += (_, f) => { if (f.PrimaryText == "译：hello") shown.TrySetResult(); };
        controller.SubtitleUpdated += (_, _) => speechEvents++;
        await controller.StartAsync(Options());
        await shown.Task.WaitAsync(TimeSpan.FromSeconds(2));
        speech.Emit(new("old", "", true, DateTimeOffset.Now, "old", 1));
        Assert.Equal(0, speechEvents); Assert.Equal(0, capture.Starts); Assert.Equal(0, speech.Starts);
        Assert.Equal(0, speech.SubmittedBytes);
        await controller.StopAsync(); Assert.True(source.Stopped); Assert.False(controller.IsRunning);
    }

    [Fact]
    public async Task AutoFallback_RecoversAfterCooldown_AndStopsAudio()
    {
        var capture = new TestBrowserAudioCapture(); var speech = new TestBrowserSpeechService();
        var source = new TestBrowserSource(); var clock = new BrowserTestClock();
        await using var controller = new TranslationSessionController(capture, speech, source, new TestTextTranslator(), clock);
        await controller.StartAsync(Options());
        await Task.Delay(70); clock.Advance(3.1);
        await UntilAsync(() => capture.IsRunning);
        source.Latest = TestBrowserSource.Snapshot();
        await Task.Delay(70); clock.Advance(2);
        source.Latest = TestBrowserSource.Snapshot() with { Sequence = 2 };
        await Task.Delay(70); Assert.False(controller.UsingBrowser);
        clock.Advance(8.1); source.Latest = TestBrowserSource.Snapshot() with { Sequence = 3 };
        await UntilAsync(() => controller.UsingBrowser);
        Assert.False(capture.IsRunning); Assert.False(speech.IsRunning); Assert.Equal(1, capture.Starts);
    }

    [Fact]
    public async Task ConnectedBridgeWithoutMessages_FallsBackFiveSecondsAfterLastProgress()
    {
        var capture = new TestBrowserAudioCapture(); var clock = new BrowserTestClock();
        var source = new TestBrowserSource { Latest = TestBrowserSource.Snapshot() };
        await using var controller = new TranslationSessionController(capture, new TestBrowserSpeechService(), source, new TestTextTranslator(), clock);
        await controller.StartAsync(Options()); await UntilAsync(() => controller.UsingBrowser);
        clock.Advance(4.9); await Task.Delay(70);
        Assert.Equal(0, capture.Starts);
        clock.Advance(.2); await UntilAsync(() => capture.IsRunning);
        Assert.False(controller.UsingBrowser); Assert.Equal(1, capture.Starts);
    }

    [Fact]
    public async Task EmptyTrackAndPause_DoNotTriggerFallback()
    {
        var capture = new TestBrowserAudioCapture(); var clock = new BrowserTestClock();
        var source = new TestBrowserSource { Latest = TestBrowserSource.Snapshot() with { Paused = true } };
        await using var controller = new TranslationSessionController(capture, new TestBrowserSpeechService(), source, new TestTextTranslator(), clock);
        await controller.StartAsync(Options()); await UntilAsync(() => controller.UsingBrowser);
        for (var i = 0; i < 4; i++)
        {
            clock.Advance(2); source.Latest = source.Latest with { Sequence = i + 2 }; await Task.Delay(70);
        }
        Assert.True(controller.UsingBrowser); Assert.Equal(0, capture.Starts);
    }

    [Fact]
    public async Task BrowserOnly_DoesNotFallbackWhenUnavailable()
    {
        var capture = new TestBrowserAudioCapture(); var clock = new BrowserTestClock();
        await using var controller = new TranslationSessionController(capture, new TestBrowserSpeechService(), new TestBrowserSource(), new TestTextTranslator(), clock);
        await controller.StartAsync(Options(SubtitleInputMode.BrowserOnly)); await Task.Delay(70);
        clock.Advance(20); await Task.Delay(70);
        Assert.Equal(0, capture.Starts); Assert.True(controller.IsRunning);
    }

    [Fact]
    public async Task ClosedMedia_EndsSession_AndCanRestart()
    {
        var source = new TestBrowserSource { Latest = TestBrowserSource.Snapshot() };
        await using var controller = new TranslationSessionController(new TestBrowserAudioCapture(), new TestBrowserSpeechService(), source, new TestTextTranslator());
        await controller.StartAsync(Options()); await UntilAsync(() => controller.UsingBrowser);
        source.Latest = source.Latest with { Ended = true, Sequence = 2 };
        await UntilAsync(() => !controller.IsRunning);
        source.Latest = TestBrowserSource.Snapshot();
        await controller.StartAsync(Options()); await UntilAsync(() => controller.UsingBrowser);
        Assert.Equal(2, source.Starts);
    }

    [Fact]
    public async Task StopFailure_StillDisposesBrowserAndTextResources()
    {
        var source = new TestBrowserSource { Latest = TestBrowserSource.Snapshot(), StopError = new InvalidOperationException("test stop failure") };
        var text = new TestTextTranslator();
        var controller = new TranslationSessionController(new TestBrowserAudioCapture(), new TestBrowserSpeechService(), source, text);
        await controller.StartAsync(Options()); await UntilAsync(() => controller.UsingBrowser);
        await Assert.ThrowsAsync<InvalidOperationException>(() => controller.DisposeAsync().AsTask());
        Assert.True(source.Disposed); Assert.True(text.Disposed); Assert.False(controller.IsRunning);
        await controller.DisposeAsync();
    }

    [Fact]
    public async Task ExplicitSystemAudio_DoesNotStartBrowser()
    {
        var capture = new TestBrowserAudioCapture(); var source = new TestBrowserSource();
        await using var controller = new TranslationSessionController(capture, new TestBrowserSpeechService(), source, new TestTextTranslator());
        await controller.StartAsync(Options(SubtitleInputMode.SystemAudio));
        Assert.Equal(1, capture.Starts); Assert.Equal(0, source.Starts);
    }

    private static async Task UntilAsync(Func<bool> predicate)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        while (!predicate()) await Task.Delay(10, timeout.Token);
    }
}
