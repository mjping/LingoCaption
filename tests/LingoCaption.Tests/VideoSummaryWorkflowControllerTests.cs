using LingoCaption.Media;
using LingoCaption.Models;
using LingoCaption.Services;
using LingoCaption.Translation;

namespace LingoCaption.Tests;

public sealed class VideoSummaryWorkflowControllerTests
{
    [Fact]
    public async Task StartAsync_RunsEveryStageInOrderAndCompletes()
    {
        var calls = new List<string>();
        var media = CreateMedia();
        var extractor = new FakeExtractor(calls, media);
        var transcription = new FakeTranscription(calls);
        var summarization = new FakeSummarization(calls);
        var writer = new FakeWriter(calls);
        await using var controller = new VideoSummaryWorkflowController(
            extractor,
            transcription,
            summarization,
            writer);
        controller.SetRequest(new VideoSummaryRequest("input.mp4", "output.md"));

        var result = await controller.StartAsync();

        Assert.Equal(["probe", "extract", "transcribe", "summarize", "write"], calls);
        Assert.Equal(VideoSummaryWorkflowState.Completed, controller.State);
        Assert.Equal(Path.GetFullPath("output.md"), result.OutputPath);
        Assert.Equal(1, result.TranscriptSegmentCount);
    }

    [Fact]
    public async Task CancelAsync_CancelsCurrentStageAndPublishesCancelledState()
    {
        var entered = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var extractor = new BlockingExtractor(entered);
        await using var controller = new VideoSummaryWorkflowController(
            extractor,
            new FakeTranscription([]),
            new FakeSummarization([]),
            new FakeWriter([]));
        controller.SetRequest(new VideoSummaryRequest("input.mp4", "output.md"));

        var task = controller.StartAsync();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await controller.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        Assert.Equal(VideoSummaryWorkflowState.Cancelled, controller.State);
    }

    [Fact]
    public async Task FailedStage_DoesNotContinueAndRequestCanBeRetried()
    {
        var calls = new List<string>();
        var transcription = new FailOnceTranscription(calls);
        await using var controller = new VideoSummaryWorkflowController(
            new FakeExtractor(calls, CreateMedia()),
            transcription,
            new FakeSummarization(calls),
            new FakeWriter(calls));
        controller.SetRequest(new VideoSummaryRequest("input.mp4", "output.md"));

        await Assert.ThrowsAsync<InvalidOperationException>(() => controller.StartAsync());

        Assert.Equal(VideoSummaryWorkflowState.Failed, controller.State);
        Assert.Equal(["probe", "extract", "transcribe"], calls);

        calls.Clear();
        var result = await controller.StartAsync();

        Assert.Equal(VideoSummaryWorkflowState.Completed, controller.State);
        Assert.Equal(["probe", "extract", "transcribe", "summarize", "write"], calls);
        Assert.Equal(1, result.TranscriptSegmentCount);
    }

    private static VideoMediaInfo CreateMedia()
    {
        return new VideoMediaInfo(
            "input.mp4",
            "mov,mp4",
            TimeSpan.FromMinutes(1),
            100,
            1);
    }

    private sealed class FakeExtractor(List<string> calls, VideoMediaInfo media) : IVideoAudioExtractor
    {
        public Task<VideoMediaInfo> ProbeAsync(
            string inputPath,
            CancellationToken cancellationToken = default)
        {
            calls.Add("probe");
            return Task.FromResult(media);
        }

        public Task ExtractAudioAsync(
            string inputPath,
            VideoMediaInfo mediaInfo,
            string outputPath,
            IProgress<double>? progress = null,
            CancellationToken cancellationToken = default)
        {
            calls.Add("extract");
            return File.WriteAllBytesAsync(outputPath, [1], cancellationToken);
        }
    }

    private sealed class BlockingExtractor(TaskCompletionSource<bool> entered) : IVideoAudioExtractor
    {
        public Task<VideoMediaInfo> ProbeAsync(
            string inputPath,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(CreateMedia());
        }

        public async Task ExtractAudioAsync(
            string inputPath,
            VideoMediaInfo media,
            string outputPath,
            IProgress<double>? progress = null,
            CancellationToken cancellationToken = default)
        {
            entered.TrySetResult(true);
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }
    }

    private sealed class FakeTranscription(List<string> calls) : IBatchSpeechTranscriptionService
    {
        public Task<IReadOnlyList<TranscriptSegment>> TranscribeAsync(
            string audioPath,
            IProgress<double?>? progress = null,
            CancellationToken cancellationToken = default)
        {
            calls.Add("transcribe");
            IReadOnlyList<TranscriptSegment> segments =
            [
                new TranscriptSegment(
                    TimeSpan.Zero,
                    TimeSpan.FromSeconds(5),
                    "zh",
                    "测试内容")
            ];
            return Task.FromResult(segments);
        }
    }

    private sealed class FailOnceTranscription(List<string> calls) : IBatchSpeechTranscriptionService
    {
        private bool _failed;

        public Task<IReadOnlyList<TranscriptSegment>> TranscribeAsync(
            string audioPath,
            IProgress<double?>? progress = null,
            CancellationToken cancellationToken = default)
        {
            calls.Add("transcribe");
            if (!_failed)
            {
                _failed = true;
                throw new InvalidOperationException("模拟转写失败");
            }

            IReadOnlyList<TranscriptSegment> segments =
            [
                new TranscriptSegment(TimeSpan.Zero, TimeSpan.FromSeconds(5), "zh", "测试内容")
            ];
            return Task.FromResult(segments);
        }
    }

    private sealed class FakeSummarization(List<string> calls) : ITranscriptSummarizationService
    {
        public Task<StructuredVideoSummary> SummarizeAsync(
            TranscriptDocument transcript,
            IProgress<double>? progress = null,
            CancellationToken cancellationToken = default)
        {
            calls.Add("summarize");
            return Task.FromResult(new StructuredVideoSummary(
                "标题",
                "概述",
                ["要点"],
                [new SummaryTimelineSection(TimeSpan.Zero, TimeSpan.FromSeconds(5), "章节", "内容")],
                "结论"));
        }
    }

    private sealed class FakeWriter(List<string> calls) : ISummaryDocumentWriter
    {
        public Task WriteAsync(
            string outputPath,
            VideoMediaInfo media,
            StructuredVideoSummary summary,
            CancellationToken cancellationToken = default)
        {
            calls.Add("write");
            return Task.CompletedTask;
        }
    }
}
