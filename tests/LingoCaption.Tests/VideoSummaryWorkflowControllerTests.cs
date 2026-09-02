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
        var frameExtractor = new FakeFrameExtractor(calls);
        await using var controller = new VideoSummaryWorkflowController(
            new FakeExtractor(calls, media),
            frameExtractor,
            new FakeTranscription(calls),
            new FakeSummarization(calls),
            new FakeWriter(calls));
        VideoSummaryStateChangedEventArgs? completedState = null;
        controller.StateChanged += (_, state) =>
        {
            if (state.State == VideoSummaryWorkflowState.Completed)
            {
                completedState = state;
            }
        };
        controller.SetRequest(new VideoSummaryRequest(
            "input.mp4",
            "output.md",
            VideoFrameSamplingPreset.Detailed));

        var result = await controller.StartAsync();

        Assert.Equal(
            ["probe", "frames", "extract", "transcribe", "summarize", "write"],
            calls);
        Assert.Equal(VideoSummaryWorkflowState.Completed, controller.State);
        Assert.Equal(Path.GetFullPath("output.md"), result.OutputPath);
        Assert.Equal(1, result.TranscriptSegmentCount);
        Assert.Equal(1, result.AnalyzedFrameCount);
        Assert.Equal(1, result.EmbeddedFrameCount);
        Assert.Equal(VideoFrameSamplingPreset.Detailed, frameExtractor.LastPreset);
        var completedMessage = Assert.IsType<string>(completedState?.Message);
        Assert.Contains("分析 1 帧", completedMessage);
        Assert.Contains("报告保留 1 张", completedMessage);
        Assert.NotNull(frameExtractor.LastFramePath);
        Assert.False(File.Exists(frameExtractor.LastFramePath));
    }

    [Fact]
    public void VideoSummaryRequest_DefaultsToBalancedSampling()
    {
        var request = new VideoSummaryRequest("input.mp4", "output.md");

        Assert.Equal(VideoFrameSamplingPreset.Balanced, request.SamplingPreset);
    }

    [Theory]
    [MemberData(nameof(FrameExtractionProgressCases))]
    public void MapFrameExtractionProgress_UsesDetailedChineseMessage(
        VideoFrameExtractionProgress extractionProgress,
        string expectedMessage)
    {
        var progress = VideoSummaryWorkflowController.MapFrameExtractionProgress(
            extractionProgress);

        Assert.Equal(VideoSummaryStage.ExtractingFrames, progress.Stage);
        Assert.Equal(expectedMessage, progress.Message);
        Assert.Equal(extractionProgress.Fraction, progress.Fraction);
    }

    public static TheoryData<VideoFrameExtractionProgress, string> FrameExtractionProgressCases =>
        new()
        {
            {
                new VideoFrameExtractionProgress(
                    VideoFrameExtractionStage.Scanning,
                    CandidateCount: 17,
                    Fraction: 0.25),
                "检测到 17 个变化候选"
            },
            {
                new VideoFrameExtractionProgress(
                    VideoFrameExtractionStage.Refining,
                    CandidateCount: 17,
                    PlannedFrameCount: 9,
                    Fraction: 0.5),
                "检测到 17 个变化候选，计划抽取 9 帧"
            },
            {
                new VideoFrameExtractionProgress(
                    VideoFrameExtractionStage.Extracting,
                    PlannedFrameCount: 9,
                    CompletedFrameCount: 4,
                    Fraction: 4d / 9),
                "正在提取 4/9 张关键帧…"
            }
        };

    [Fact]
    public async Task StartAsync_SilentVideoSkipsAudioAndUsesVisualSummary()
    {
        var calls = new List<string>();
        var media = CreateMedia(audioStreamIndex: null);
        await using var controller = new VideoSummaryWorkflowController(
            new FakeExtractor(calls, media),
            new FakeFrameExtractor(calls),
            new FakeTranscription(calls),
            new FakeSummarization(calls),
            new FakeWriter(calls));
        controller.SetRequest(new VideoSummaryRequest("silent.mp4", "silent.md"));

        var result = await controller.StartAsync();

        Assert.Equal(["probe", "frames", "summarize", "write"], calls);
        Assert.Equal(0, result.TranscriptSegmentCount);
        Assert.Equal(VideoSummaryWorkflowState.Completed, controller.State);
    }

    [Fact]
    public async Task CancelAsync_CancelsCurrentStageAndPublishesCancelledState()
    {
        var entered = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        await using var controller = new VideoSummaryWorkflowController(
            new FakeExtractor([], CreateMedia()),
            new BlockingFrameExtractor(entered),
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
    public async Task FailedTranscription_DoesNotContinueAndRequestCanBeRetried()
    {
        var calls = new List<string>();
        var transcription = new FailOnceTranscription(calls);
        await using var controller = new VideoSummaryWorkflowController(
            new FakeExtractor(calls, CreateMedia()),
            new FakeFrameExtractor(calls),
            transcription,
            new FakeSummarization(calls),
            new FakeWriter(calls));
        controller.SetRequest(new VideoSummaryRequest("input.mp4", "output.md"));

        await Assert.ThrowsAsync<InvalidOperationException>(() => controller.StartAsync());

        Assert.Equal(VideoSummaryWorkflowState.Failed, controller.State);
        Assert.Equal(["probe", "frames", "extract", "transcribe"], calls);

        calls.Clear();
        var result = await controller.StartAsync();

        Assert.Equal(VideoSummaryWorkflowState.Completed, controller.State);
        Assert.Equal(
            ["probe", "frames", "extract", "transcribe", "summarize", "write"],
            calls);
        Assert.Equal(1, result.TranscriptSegmentCount);
    }

    [Fact]
    public async Task VisualSummaryFailure_DoesNotWriteAudioOnlyReport()
    {
        var calls = new List<string>();
        await using var controller = new VideoSummaryWorkflowController(
            new FakeExtractor(calls, CreateMedia()),
            new FakeFrameExtractor(calls),
            new FakeTranscription(calls),
            new FailingSummarization(calls),
            new FakeWriter(calls));
        controller.SetRequest(new VideoSummaryRequest("input.mp4", "output.md"));

        await Assert.ThrowsAsync<InvalidOperationException>(() => controller.StartAsync());

        Assert.Equal(VideoSummaryWorkflowState.Failed, controller.State);
        Assert.DoesNotContain("write", calls);
    }

    private static VideoMediaInfo CreateMedia(int? audioStreamIndex = 1)
    {
        return new VideoMediaInfo(
            "input.mp4",
            "mov,mp4",
            TimeSpan.FromMinutes(1),
            100,
            0,
            audioStreamIndex);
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

    private sealed class FakeFrameExtractor(List<string> calls) : IVideoFrameExtractor
    {
        public string? LastFramePath { get; private set; }
        public VideoFrameSamplingPreset? LastPreset { get; private set; }

        public async Task<IReadOnlyList<VideoFrame>> ExtractFramesAsync(
            string inputPath,
            VideoMediaInfo media,
            string outputDirectory,
            VideoFrameSamplingPreset preset,
            IProgress<VideoFrameExtractionProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            calls.Add("frames");
            LastPreset = preset;
            Directory.CreateDirectory(outputDirectory);
            LastFramePath = Path.Combine(outputDirectory, "frame-0001.jpg");
            await File.WriteAllBytesAsync(LastFramePath, [1, 2, 3], cancellationToken);
            return [new VideoFrame("frame-0001", TimeSpan.FromSeconds(5), LastFramePath)];
        }
    }

    private sealed class BlockingFrameExtractor(TaskCompletionSource<bool> entered)
        : IVideoFrameExtractor
    {
        public async Task<IReadOnlyList<VideoFrame>> ExtractFramesAsync(
            string inputPath,
            VideoMediaInfo media,
            string outputDirectory,
            VideoFrameSamplingPreset preset,
            IProgress<VideoFrameExtractionProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            entered.TrySetResult(true);
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return [];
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

    private sealed class FakeSummarization(List<string> calls) : IVideoSummarizationService
    {
        public Task<StructuredVideoSummary> SummarizeAsync(
            VideoSummaryDocument document,
            IProgress<double>? progress = null,
            CancellationToken cancellationToken = default)
        {
            calls.Add("summarize");
            var frame = Assert.Single(document.Frames);
            return Task.FromResult(new StructuredVideoSummary(
                "标题",
                "概述",
                ["要点"],
                [
                    new SummaryTimelineSection(
                        TimeSpan.Zero,
                        TimeSpan.FromSeconds(5),
                        "章节",
                        "内容",
                        frame.Id)
                ],
                "结论"));
        }
    }

    private sealed class FailingSummarization(List<string> calls) : IVideoSummarizationService
    {
        public Task<StructuredVideoSummary> SummarizeAsync(
            VideoSummaryDocument document,
            IProgress<double>? progress = null,
            CancellationToken cancellationToken = default)
        {
            calls.Add("summarize");
            throw new InvalidOperationException("模拟视觉模型失败");
        }
    }

    private sealed class FakeWriter(List<string> calls) : ISummaryDocumentWriter
    {
        public Task<int> WriteAsync(
            string outputPath,
            VideoSummaryDocument document,
            StructuredVideoSummary summary,
            CancellationToken cancellationToken = default)
        {
            calls.Add("write");
            return Task.FromResult(1);
        }
    }
}
