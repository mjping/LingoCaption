using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Threading;
using LingoCaption.Models;
using LingoCaption.Services;

namespace LingoCaption.Tests;

public sealed class OverlayWindowSmokeTests
{
    [Fact]
    public Task TimedFrame_ShowsOriginalTextAndClearsItWithTheCue()
    {
        return RunOnStaThreadAsync(() =>
        {
            var window = new OverlayWindow();
            try
            {
                window.Configure(TranslationSessionOptions.SessionMode.Translation, showSource: true, fontSize: 34);
                window.ShowSession();
                var frame = new TimedSubtitleFrame(1, "video", "cue", "浏览器字幕", "Browser captions", 0, 0, 4, true);
                window.UpdateTimedSubtitle(frame);
                window.UpdateLayout();
                Assert.Equal("Browser captions", new System.Windows.Documents.TextRange(
                    window.SecondaryText.ContentStart, window.SecondaryText.ContentEnd).Text);
                Assert.Equal(Visibility.Visible, window.SecondaryText.Visibility);
                window.UpdateTimedSubtitle(frame with { SecondaryText = "" });
                Assert.Equal(Visibility.Collapsed, window.SecondaryText.Visibility);
                window.UpdateTimedSubtitle(frame with { PrimaryText = "", SecondaryText = "" });
                Assert.Equal(Visibility.Collapsed, window.SubtitlePanel.Visibility);
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public Task CachedBrowserCues_ReachWpfWithin250MillisecondsAtP95()
    {
        return RunOnStaThreadAsync(() =>
        {
            var window = CreateCaptionWindow();
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var source = new TestBrowserSource();
            var cues = Enumerable.Range(0, 10).Select(i => new LingoCaption.BrowserProtocol.BrowserCue(
                i.ToString(), 0, $"字幕 {i}", .2 + i * .25, .45 + i * .25)).ToArray();
            source.Latest = TestBrowserSource.Snapshot(0, cues) with { Language = "zh" };
            var controller = new TranslationSessionController(new TestBrowserAudioCapture(),
                new TestBrowserSpeechService(), source, new TestTextTranslator());
            var delays = new Dictionary<string, double>();
            controller.TimedSubtitleUpdated += (_, frame) => window.Dispatcher.BeginInvoke(() =>
            {
                if (!controller.IsCurrentFrame(frame) || string.IsNullOrEmpty(frame.CueId)) return;
                window.UpdateTimedSubtitle(frame);
                if (!delays.ContainsKey(frame.CueId)) delays[frame.CueId] = (clock.Elapsed.TotalSeconds - frame.Start) * 1000;
            });
            try
            {
                clock.Restart();
                controller.StartAsync(new(TranslationSessionOptions.SessionMode.Translation, "zh", "zh", false)).GetAwaiter().GetResult();
                PumpDispatcherUntil(() => delays.Count == 10, TimeSpan.FromSeconds(3.5));
                Assert.Equal(10, delays.Count);
                var p95 = delays.Values.Order().ElementAt((int)Math.Ceiling(delays.Count * .95) - 1);
                Assert.InRange(p95, 0, 250);
            }
            finally
            {
                var disposal = controller.DisposeAsync().AsTask();
                PumpDispatcherUntil(() => disposal.IsCompleted, TimeSpan.FromSeconds(1));
                disposal.GetAwaiter().GetResult();
                window.Close();
            }
        });
    }

    [Fact]
    public Task TimedFrame_ReplacesSpeechQueueAndUsesMediaTimeForPagination()
    {
        return RunOnStaThreadAsync(() =>
        {
            var window = CreateCaptionWindow();
            try
            {
                window.UpdateSubtitle(CreateUpdate(5, "过时的语音字幕", 7));
                var text = string.Join(" ", Enumerable.Range(0, 60).Select(i => $"word{i}"));
                var frame = new TimedSubtitleFrame(1, "video", "cue", text, "", 0, 0, 10, true);
                window.UpdateTimedSubtitle(frame);
                var first = window.PrimaryText.Text;
                Assert.Contains("word0", first);
                Assert.DoesNotContain("过时", first);
                window.UpdateTimedSubtitle(frame with { Position = 9.9 });
                Assert.Contains("word59", window.PrimaryText.Text);
                Assert.NotEqual(first, window.PrimaryText.Text);
                window.UpdateTimedSubtitle(frame with { Generation = 2 });
                Assert.Equal(first, window.PrimaryText.Text);
                window.UpdateTimedSubtitle(frame with { PrimaryText = "" });
                Assert.Equal(Visibility.Collapsed, window.SubtitlePanel.Visibility);
            }
            finally { window.Close(); }
        });
    }

    [Theory]
    [InlineData(1.0)]
    [InlineData(1.5)]
    [InlineData(2.0)]
    public Task TimedFrame_RendersAtCommonPixelDensities(double scale)
    {
        return RunOnStaThreadAsync(() =>
        {
            var window = CreateCaptionWindow();
            try
            {
                window.UpdateTimedSubtitle(new(1, "video", "cue", "浏览器字幕跟随视频进度显示。", "", 0, 0, 4, true));
                window.UpdateLayout();
                var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap(
                    (int)Math.Ceiling(window.ActualWidth * scale), (int)Math.Ceiling(window.ActualHeight * scale),
                    96 * scale, 96 * scale, System.Windows.Media.PixelFormats.Pbgra32);
                bitmap.Render(window);
                Assert.True(bitmap.PixelWidth > 0);
                Assert.Equal(Visibility.Visible, window.SubtitlePanel.Visibility);
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public Task ShowPreview_LoadsXamlAndDisplaysSubtitlePanel()
    {
        return RunOnStaThreadAsync(() =>
        {
            var window = new OverlayWindow();
            try
            {
                window.Configure(
                    TranslationSessionOptions.SessionMode.Translation,
                    showSource: false,
                    fontSize: 34);
                window.ShowPreview();

                Assert.True(window.IsVisible);
                Assert.Equal("LingoCaption 字幕", window.Title);
                Assert.Equal(Visibility.Visible, window.SubtitlePanel.Visibility);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public Task StableNewSegment_ImmediatelyReplacesIncompleteSegment()
    {
        return RunOnStaThreadAsync(() =>
        {
            var window = CreateCaptionWindow();
            try
            {
                window.UpdateSubtitle(CreateUpdate(1, "旧字幕", stableTextLength: 3));
                window.UpdateSubtitle(CreateUpdate(2, "新的字幕", stableTextLength: 4));

                Assert.Contains("新的字幕", window.PrimaryText.Text, StringComparison.Ordinal);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public Task FinalNewSegment_ImmediatelyReplacesIncompleteSegment()
    {
        return RunOnStaThreadAsync(() =>
        {
            var window = CreateCaptionWindow();
            try
            {
                window.UpdateSubtitle(CreateUpdate(1, "旧字幕", stableTextLength: 2));
                window.UpdateSubtitle(CreateUpdate(
                    2,
                    "最终新字幕",
                    stableTextLength: 0,
                    isFinal: true));

                Assert.Contains("最终新字幕", window.PrimaryText.Text, StringComparison.Ordinal);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public Task SpeechStoppedSegment_IsImmediatelyReplacedByNewVisibleSegment()
    {
        return RunOnStaThreadAsync(() =>
        {
            var window = CreateCaptionWindow();
            try
            {
                window.UpdateSubtitle(CreateUpdate(1, "第一句话", stableTextLength: 2));
                window.UpdateSubtitle(CreateUpdate(2, "新", stableTextLength: 1));
                window.UpdateSubtitle(CreateUpdate(
                    1,
                    "第一句话。",
                    stableTextLength: 2,
                    speechStopped: true));

                Assert.Equal("新", window.PrimaryText.Text);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public Task BacklogOfMoreThanThreeSegments_SkipsToNewestSegment()
    {
        return RunOnStaThreadAsync(() =>
        {
            var window = CreateCaptionWindow();
            try
            {
                var history = new SubtitleHistory();
                SubtitleUpdate[] updates =
                [
                    CreateUpdate(10, "当前", stableTextLength: 1),
                    CreateUpdate(11, "十一", stableTextLength: 1),
                    CreateUpdate(12, "十二", stableTextLength: 1),
                    CreateUpdate(13, "十三", stableTextLength: 1),
                    CreateUpdate(14, "最新十四", stableTextLength: 1)
                ];
                foreach (var update in updates)
                {
                    history.Update(update);
                    window.UpdateSubtitle(update);
                }

                Assert.Contains("最新十四", window.PrimaryText.Text, StringComparison.Ordinal);
                var copyText = history.CreateCopyText();
                Assert.All(updates, update => Assert.Contains(
                    update.PrimaryText,
                    copyText,
                    StringComparison.Ordinal));
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public Task LateFinalFromOlderSegment_DoesNotReplaceCurrentSegment()
    {
        return RunOnStaThreadAsync(() =>
        {
            var window = CreateCaptionWindow();
            try
            {
                window.UpdateSubtitle(CreateUpdate(1, "旧字幕", stableTextLength: 2));
                window.UpdateSubtitle(CreateUpdate(2, "当前字幕", stableTextLength: 4));
                window.UpdateSubtitle(CreateUpdate(
                    1,
                    "旧字幕最终结果",
                    stableTextLength: 7,
                    isFinal: true,
                    speechStopped: true));

                Assert.Contains("当前字幕", window.PrimaryText.Text, StringComparison.Ordinal);
                Assert.DoesNotContain("旧字幕最终结果", window.PrimaryText.Text, StringComparison.Ordinal);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public Task UnreliableNewSegment_ReplacesIncompleteSegmentWithinMaximumDelay()
    {
        return RunOnStaThreadAsync(() =>
        {
            var window = CreateCaptionWindow();
            try
            {
                window.UpdateSubtitle(CreateUpdate(
                    1,
                    new string('甲', 200),
                    stableTextLength: 0));
                window.UpdateSubtitle(CreateUpdate(2, "二", stableTextLength: 1));
                window.UpdateSubtitle(CreateUpdate(
                    1,
                    new string('甲', 201),
                    stableTextLength: 0));

                PumpDispatcherUntil(
                    () => window.PrimaryText.Text.Contains('二', StringComparison.Ordinal),
                    TimeSpan.FromSeconds(1));

                Assert.Equal("二", window.PrimaryText.Text);
            }
            finally
            {
                window.Close();
            }
        });
    }

    private static OverlayWindow CreateCaptionWindow()
    {
        var window = new OverlayWindow();
        window.Configure(
            TranslationSessionOptions.SessionMode.Caption,
            showSource: false,
            fontSize: 34);
        window.ShowSession();
        return window;
    }

    private static SubtitleUpdate CreateUpdate(
        long sequence,
        string text,
        int stableTextLength,
        bool isFinal = false,
        bool speechStopped = false)
    {
        return new SubtitleUpdate(
            text,
            string.Empty,
            isFinal,
            DateTimeOffset.Now,
            $"segment-{sequence}",
            sequence,
            PrimaryStableTextLength: stableTextLength,
            PrimaryPredictedStableTextLength: stableTextLength,
            SpeechStopped: speechStopped);
    }

    private static void PumpDispatcherUntil(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTimeOffset.Now + timeout;
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(20)
        };
        timer.Tick += (_, _) =>
        {
            if (!condition() && DateTimeOffset.Now < deadline)
            {
                return;
            }

            timer.Stop();
            frame.Continue = false;
        };
        timer.Start();
        Dispatcher.PushFrame(frame);
    }

    private static async Task RunOnStaThreadAsync(Action action)
    {
        var completed = new TaskCompletionSource<Exception?>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                action();
                completed.TrySetResult(null);
            }
            catch (Exception ex)
            {
                completed.TrySetResult(ex);
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();

        var exception = await completed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        thread.Join(TimeSpan.FromSeconds(5));
        if (exception is not null)
        {
            ExceptionDispatchInfo.Capture(exception).Throw();
        }
    }
}
