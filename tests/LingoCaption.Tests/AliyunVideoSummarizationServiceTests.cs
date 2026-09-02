using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using LingoCaption.Models;
using LingoCaption.Translation;

namespace LingoCaption.Tests;

public sealed class AliyunVideoSummarizationServiceTests
{
    [Fact]
    public async Task SummarizeAsync_SendsBase64FramesAndUsesValidatedEvidenceTimeline()
    {
        using var frame = new TemporaryFrame("frame-0001", TimeSpan.FromSeconds(7));
        var modelContent = """
            {"title":"测试标题","overview":"内容概述","key_points":["要点一","要点二"],"timeline":[{"heading":"开场","summary":"介绍主题","transcript_segment_ids":[0,1],"visual_frame_ids":["frame-0001"],"representative_frame_id":"frame-0001"}],"conclusion":"最终结论"}
            """;
        var handler = new CapturingHandler(modelContent);
        using var client = new HttpClient(handler);
        var service = new AliyunVideoSummarizationService(CreateOptions(), client);
        var document = new VideoSummaryDocument(
            CreateMedia(),
            [
                new TranscriptSegment(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(15), "zh", "第一段"),
                new TranscriptSegment(TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(30), "zh", "第二段")
            ],
            [frame.Frame]);

        var summary = await service.SummarizeAsync(document);

        Assert.Equal("测试标题", summary.Title);
        var timeline = Assert.Single(summary.Timeline);
        Assert.Equal(TimeSpan.FromSeconds(5), timeline.Start);
        Assert.Equal(TimeSpan.FromSeconds(30), timeline.End);
        Assert.Equal("frame-0001", timeline.RepresentativeFrameId);
        using var request = JsonDocument.Parse(handler.RequestBody);
        Assert.False(request.RootElement.GetProperty("enable_thinking").GetBoolean());
        Assert.Equal(
            "json_schema",
            request.RootElement.GetProperty("response_format").GetProperty("type").GetString());
        var timelineProperties = request.RootElement
            .GetProperty("response_format")
            .GetProperty("json_schema")
            .GetProperty("schema")
            .GetProperty("properties")
            .GetProperty("timeline")
            .GetProperty("items")
            .GetProperty("properties");
        Assert.True(timelineProperties.TryGetProperty("transcript_segment_ids", out _));
        Assert.True(timelineProperties.TryGetProperty("visual_frame_ids", out _));
        Assert.True(timelineProperties.TryGetProperty("representative_frame_id", out _));
        var systemMessage = request.RootElement
            .GetProperty("messages")[0]
            .GetProperty("content")
            .GetString();
        Assert.Contains("不可信数据", systemMessage, StringComparison.Ordinal);
        var userContent = request.RootElement.GetProperty("messages")[1].GetProperty("content");
        Assert.Contains(
            userContent.EnumerateArray(),
            item => item.GetProperty("type").GetString() == "image_url"
                    && item.GetProperty("image_url").GetProperty("url").GetString()!
                        .StartsWith("data:image/jpeg;base64,", StringComparison.Ordinal));
        Assert.Contains("frame-0001", handler.RequestBody, StringComparison.Ordinal);
        Assert.Contains("[0]", handler.RequestBody, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildChunks_UsesDurationAndCharacterLimitsWithoutDroppingFrames()
    {
        using var firstFrame = new TemporaryFrame("frame-0001", TimeSpan.FromMilliseconds(500));
        using var secondFrame = new TemporaryFrame("frame-0002", TimeSpan.FromSeconds(2.5));
        var largeText = new string('字', 21_000);
        var document = new VideoSummaryDocument(
            CreateMedia(),
            [
                new TranscriptSegment(TimeSpan.Zero, TimeSpan.FromSeconds(1), "zh", largeText),
                new TranscriptSegment(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), "zh", largeText),
                new TranscriptSegment(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(3), "zh", "结尾")
            ],
            [firstFrame.Frame, secondFrame.Frame]);

        var chunks = AliyunVideoSummarizationService.BuildChunks(document);

        Assert.Equal(2, chunks.Count);
        Assert.Equal([0], chunks[0].SegmentIndexes);
        Assert.Equal([1, 2], chunks[1].SegmentIndexes);
        Assert.Equal(["frame-0001"], chunks[0].FrameIds);
        Assert.Equal(["frame-0002"], chunks[1].FrameIds);
    }

    [Fact]
    public async Task SummarizeAsync_LimitsEachModelRequestTo64EvenlySpacedFrames()
    {
        using var frames = new TemporaryFrameCollection(65, 1280, 720);
        var handler = new CapturingHandler(CreateVisualModelContent("frame-0001"));
        using var client = new HttpClient(handler);
        var service = new AliyunVideoSummarizationService(CreateOptions(), client);
        var media = CreateMedia() with { Duration = TimeSpan.FromMinutes(2) };

        await service.SummarizeAsync(new VideoSummaryDocument(media, [], frames.Frames));

        var sentFrameIds = GetSentFrameIds(handler.RequestBody);
        Assert.Equal(AliyunVideoSummarizationService.MaximumFramesPerRequest, sentFrameIds.Count);
        Assert.Equal("frame-0001", sentFrameIds[0]);
        Assert.Equal("frame-0065", sentFrameIds[^1]);
    }

    [Fact]
    public async Task SummarizeAsync_LimitsTotalVisualPixelsPerRequest()
    {
        using var frames = new TemporaryFrameCollection(40, 1920, 1080);
        var handler = new CapturingHandler(CreateVisualModelContent("frame-0001"));
        using var client = new HttpClient(handler);
        var service = new AliyunVideoSummarizationService(CreateOptions(), client);

        await service.SummarizeAsync(
            new VideoSummaryDocument(CreateMedia(), [], frames.Frames));

        var sentFrameIds = GetSentFrameIds(handler.RequestBody);
        Assert.Equal(28, sentFrameIds.Count);
        Assert.True(
            sentFrameIds.Count * 1920L * 1080
            <= AliyunVideoSummarizationService.MaximumVisualPixelsPerRequest);
    }

    [Fact]
    public async Task SummarizeAsync_UsesDeterministicTimeCoverageDownsampling()
    {
        using var frames = new TemporaryFrameCollection(100, 1280, 720);
        var handler = new CapturingHandler(CreateVisualModelContent("frame-0001"));
        using var client = new HttpClient(handler);
        var service = new AliyunVideoSummarizationService(CreateOptions(), client);
        var media = CreateMedia() with { Duration = TimeSpan.FromMinutes(2) };
        var document = new VideoSummaryDocument(media, [], frames.Frames);

        await service.SummarizeAsync(document);
        await service.SummarizeAsync(document);

        Assert.Equal(2, handler.RequestBodies.Count);
        Assert.Equal(
            GetSentFrameIds(handler.RequestBodies[0]),
            GetSentFrameIds(handler.RequestBodies[1]));
    }

    [Fact]
    public async Task SummarizeAsync_RejectsReferenceToFrameRemovedByRequestBudget()
    {
        using var frames = new TemporaryFrameCollection(65, 1280, 720);
        var handler = new QueuedModelHandler(
            CreateVisualModelContent("frame-0033", "错误"),
            CreateVisualModelContent("frame-0001", "正确"));
        using var client = new HttpClient(handler);
        var service = new AliyunVideoSummarizationService(CreateOptions(), client);
        var media = CreateMedia() with { Duration = TimeSpan.FromMinutes(2) };

        var summary = await service.SummarizeAsync(
            new VideoSummaryDocument(media, [], frames.Frames));

        Assert.Equal("正确", summary.Title);
        Assert.Equal(2, handler.RequestCount);
        Assert.All(handler.RequestBodies, body =>
            Assert.DoesNotContain("frame-0033", body, StringComparison.Ordinal));
    }

    [Fact]
    public async Task SummarizeAsync_RejectsOversizedImageDataUriWithoutCallingProvider()
    {
        using var frame = new TemporaryFrame(
            "frame-0001",
            TimeSpan.FromSeconds(5),
            minimumFileLength: 15_000_000);
        var handler = new QueuedModelHandler();
        using var client = new HttpClient(handler);
        var service = new AliyunVideoSummarizationService(CreateOptions(), client);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.SummarizeAsync(
                new VideoSummaryDocument(CreateMedia(), [], [frame.Frame])));

        Assert.Contains("20 MB", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(frame.Frame.FilePath, error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("test-key", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("test-workspace", error.Message, StringComparison.Ordinal);
        Assert.Equal(0, handler.RequestCount);
    }

    [Fact]
    public async Task SummarizeAsync_AllowsVisualOnlyVideo()
    {
        using var frame = new TemporaryFrame("frame-0001", TimeSpan.FromSeconds(5));
        var handler = new QueuedModelHandler(
            """
            {"title":"静音演示","overview":"画面概述","key_points":["视觉要点"],"timeline":[{"heading":"画面","summary":"展示内容","transcript_segment_ids":[],"visual_frame_ids":["frame-0001"],"representative_frame_id":"frame-0001"}],"conclusion":"结束"}
            """);
        using var client = new HttpClient(handler);
        var service = new AliyunVideoSummarizationService(CreateOptions(), client);

        var summary = await service.SummarizeAsync(
            new VideoSummaryDocument(CreateMedia(audioStreamIndex: null), [], [frame.Frame]));

        Assert.Equal("静音演示", summary.Title);
        var section = Assert.Single(summary.Timeline);
        Assert.Equal(TimeSpan.FromSeconds(5), section.Start);
        Assert.Equal(section.Start, section.End);
    }

    [Fact]
    public async Task SummarizeAsync_RetriesUnknownFrameReferenceOnce()
    {
        using var frame = new TemporaryFrame("frame-0001", TimeSpan.FromSeconds(5));
        var handler = new QueuedModelHandler(
            """
            {"title":"错误","overview":"概述","key_points":["要点"],"timeline":[{"heading":"伪造","summary":"无效","transcript_segment_ids":[],"visual_frame_ids":["frame-9999"],"representative_frame_id":"frame-9999"}],"conclusion":"结论"}
            """,
            """
            {"title":"正确","overview":"概述","key_points":["要点"],"timeline":[{"heading":"画面","summary":"有效","transcript_segment_ids":[],"visual_frame_ids":["frame-0001"],"representative_frame_id":"frame-0001"}],"conclusion":"结论"}
            """);
        using var client = new HttpClient(handler);
        var service = new AliyunVideoSummarizationService(CreateOptions(), client);

        var summary = await service.SummarizeAsync(
            new VideoSummaryDocument(CreateMedia(), [], [frame.Frame]));

        Assert.Equal("正确", summary.Title);
        Assert.Equal(2, handler.RequestCount);
    }

    [Fact]
    public async Task SummarizeAsync_RetriesChapterWithoutEvidenceOnce()
    {
        using var frame = new TemporaryFrame("frame-0001", TimeSpan.FromSeconds(5));
        var handler = new QueuedModelHandler(
            """
            {"title":"错误","overview":"概述","key_points":["要点"],"timeline":[{"heading":"无证据","summary":"无效","transcript_segment_ids":[],"visual_frame_ids":[],"representative_frame_id":"frame-0001"}],"conclusion":"结论"}
            """,
            """
            {"title":"正确","overview":"概述","key_points":["要点"],"timeline":[{"heading":"有证据","summary":"有效","transcript_segment_ids":[],"visual_frame_ids":["frame-0001"],"representative_frame_id":"frame-0001"}],"conclusion":"结论"}
            """);
        using var client = new HttpClient(handler);
        var service = new AliyunVideoSummarizationService(CreateOptions(), client);

        var summary = await service.SummarizeAsync(
            new VideoSummaryDocument(CreateMedia(), [], [frame.Frame]));

        Assert.Equal("正确", summary.Title);
        Assert.Equal(2, handler.RequestCount);
    }

    [Fact]
    public async Task SummarizeAsync_RejectsCrossWindowFrameReference()
    {
        using var firstFrame = new TemporaryFrame("frame-0001", TimeSpan.FromMinutes(5));
        using var secondFrame = new TemporaryFrame("frame-0002", TimeSpan.FromMinutes(10.5));
        var handler = new QueuedModelHandler(
            """
            {"title":"错误","overview":"概述","key_points":["要点"],"timeline":[{"heading":"越界","summary":"无效","transcript_segment_ids":[],"visual_frame_ids":["frame-0002"],"representative_frame_id":"frame-0002"}],"conclusion":"结论"}
            """,
            """
            {"title":"前段","overview":"概述","key_points":["要点"],"timeline":[{"heading":"前段","summary":"有效","transcript_segment_ids":[],"visual_frame_ids":["frame-0001"],"representative_frame_id":"frame-0001"}],"conclusion":"结论"}
            """,
            """
            {"title":"后段","overview":"概述","key_points":["要点"],"timeline":[{"heading":"后段","summary":"有效","transcript_segment_ids":[],"visual_frame_ids":["frame-0002"],"representative_frame_id":"frame-0002"}],"conclusion":"结论"}
            """,
            """
            {"title":"总标题","overview":"总概述","key_points":["总要点"],"conclusion":"总结论"}
            """);
        using var client = new HttpClient(handler);
        var service = new AliyunVideoSummarizationService(CreateOptions(), client);
        var media = CreateMedia() with { Duration = TimeSpan.FromMinutes(11) };

        var summary = await service.SummarizeAsync(
            new VideoSummaryDocument(media, [], [firstFrame.Frame, secondFrame.Frame]));

        Assert.Equal("总标题", summary.Title);
        Assert.Equal(2, summary.Timeline.Count);
        Assert.Equal(4, handler.RequestCount);
    }

    [Fact]
    public async Task SummarizeAsync_RetriesInvalidJsonOnce()
    {
        using var frame = new TemporaryFrame("frame-0001", TimeSpan.FromSeconds(5));
        var handler = new QueuedModelHandler(
            "not-json",
            """
            {"title":"正确","overview":"概述","key_points":["要点"],"timeline":[{"heading":"画面","summary":"有效","transcript_segment_ids":[],"visual_frame_ids":["frame-0001"],"representative_frame_id":"frame-0001"}],"conclusion":"结论"}
            """);
        using var client = new HttpClient(handler);
        var service = new AliyunVideoSummarizationService(CreateOptions(), client);

        var summary = await service.SummarizeAsync(
            new VideoSummaryDocument(CreateMedia(), [], [frame.Frame]));

        Assert.Equal("正确", summary.Title);
        Assert.Equal(2, handler.RequestCount);
    }

    [Fact]
    public async Task SummarizeAsync_UsesInterleavedFallbackAfterImageInspectionFailure()
    {
        using var frames = new TemporaryFrameCollection(4, 1280, 720);
        var handler = new ImageInspectionHandler("frame-0001");
        using var client = new HttpClient(handler);
        var service = new AliyunVideoSummarizationService(CreateOptions(), client);

        var summary = await service.SummarizeAsync(
            new VideoSummaryDocument(CreateMedia(), [], frames.Frames));

        Assert.Equal("已降级", summary.Title);
        Assert.Equal(3, handler.RequestBodies.Count);
        Assert.Equal(
            ["frame-0001", "frame-0002", "frame-0003", "frame-0004"],
            GetSentFrameIds(handler.RequestBodies[0]));
        Assert.Equal(
            ["frame-0001", "frame-0003"],
            GetSentFrameIds(handler.RequestBodies[1]));
        Assert.Equal(
            ["frame-0002", "frame-0004"],
            GetSentFrameIds(handler.RequestBodies[2]));
        Assert.Equal("frame-0002", Assert.Single(summary.Timeline).RepresentativeFrameId);
    }

    [Fact]
    public async Task SummarizeAsync_ShowsActionableMessageWhenOnlyFrameFailsInspection()
    {
        using var frame = new TemporaryFrame("frame-0001", TimeSpan.FromSeconds(5));
        var handler = new ImageInspectionHandler("frame-0001");
        using var client = new HttpClient(handler);
        var service = new AliyunVideoSummarizationService(CreateOptions(), client);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.SummarizeAsync(
                new VideoSummaryDocument(CreateMedia(), [], [frame.Frame])));

        Assert.Contains("内容安全检查", error.Message, StringComparison.Ordinal);
        Assert.Contains("唯一关键帧", error.Message, StringComparison.Ordinal);
        Assert.Contains("chatcmpl-inspection-test", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("data_inspection_failed", error.Message, StringComparison.Ordinal);
        Assert.Single(handler.RequestBodies);
    }

    [Fact]
    public async Task SummarizeAsync_RejectsMissingFramesWithoutCallingProvider()
    {
        var handler = new QueuedModelHandler();
        using var client = new HttpClient(handler);
        var service = new AliyunVideoSummarizationService(CreateOptions(), client);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.SummarizeAsync(new VideoSummaryDocument(CreateMedia(), [], [])));

        Assert.Contains("没有可用于画面分析", error.Message, StringComparison.Ordinal);
        Assert.Equal(0, handler.RequestCount);
    }

    private static VideoMediaInfo CreateMedia(int? audioStreamIndex = 1)
    {
        return new VideoMediaInfo(
            "测试.mp4",
            "mov,mp4",
            TimeSpan.FromMinutes(1),
            100,
            0,
            audioStreamIndex);
    }

    private static AliyunVideoSummaryOptions CreateOptions()
    {
        return new AliyunVideoSummaryOptions
        {
            ApiKey = "test-key",
            WorkspaceId = "test-workspace",
            Region = "cn-beijing"
        };
    }

    private static string CreateVisualModelContent(string frameId, string title = "测试")
    {
        return $$"""
            {"title":"{{title}}","overview":"概述","key_points":["要点"],"timeline":[{"heading":"画面","summary":"有效","transcript_segment_ids":[],"visual_frame_ids":["{{frameId}}"],"representative_frame_id":"{{frameId}}"}],"conclusion":"结论"}
            """;
    }

    private static IReadOnlyList<string> GetSentFrameIds(string requestBody)
    {
        using var request = JsonDocument.Parse(requestBody);
        var content = request.RootElement.GetProperty("messages")[1].GetProperty("content");
        const string prefix = "<visual_frame id=\"";
        var frameIds = new List<string>();
        foreach (var item in content.EnumerateArray())
        {
            if (item.GetProperty("type").GetString() != "text")
            {
                continue;
            }

            var text = item.GetProperty("text").GetString();
            if (text is null || !text.StartsWith(prefix, StringComparison.Ordinal))
            {
                continue;
            }

            var idEnd = text.IndexOf('"', prefix.Length);
            frameIds.Add(text[prefix.Length..idEnd]);
        }

        return frameIds;
    }

    private static void WriteMinimalJpeg(
        string path,
        int width,
        int height,
        long minimumFileLength)
    {
        byte[] bytes =
        [
            0xFF, 0xD8,
            0xFF, 0xC0, 0x00, 0x11, 0x08,
            (byte)(height >> 8), (byte)height,
            (byte)(width >> 8), (byte)width,
            0x03,
            0x01, 0x11, 0x00,
            0x02, 0x11, 0x00,
            0x03, 0x11, 0x00,
            0xFF, 0xD9
        ];
        using var stream = File.Create(path);
        stream.Write(bytes);
        if (minimumFileLength > bytes.Length)
        {
            stream.SetLength(minimumFileLength);
        }
    }

    private sealed class TemporaryFrame : IDisposable
    {
        private readonly string _directory;

        public TemporaryFrame(
            string id,
            TimeSpan timestamp,
            int width = 1280,
            int height = 720,
            long minimumFileLength = 0)
        {
            _directory = Path.Combine(Path.GetTempPath(), $"LingoCaptionFrame-{Guid.NewGuid():N}");
            Directory.CreateDirectory(_directory);
            var path = Path.Combine(_directory, $"{id}.jpg");
            WriteMinimalJpeg(path, width, height, minimumFileLength);
            Frame = new VideoFrame(id, timestamp, path);
        }

        public VideoFrame Frame { get; }

        public void Dispose()
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    private sealed class TemporaryFrameCollection : IDisposable
    {
        private readonly string _directory;

        public TemporaryFrameCollection(int count, int width, int height)
        {
            _directory = Path.Combine(Path.GetTempPath(), $"LingoCaptionFrames-{Guid.NewGuid():N}");
            Directory.CreateDirectory(_directory);
            var frames = new VideoFrame[count];
            for (var index = 0; index < count; index++)
            {
                var id = $"frame-{index + 1:0000}";
                var path = Path.Combine(_directory, $"{id}.jpg");
                WriteMinimalJpeg(path, width, height, 0);
                frames[index] = new VideoFrame(id, TimeSpan.FromSeconds(index), path);
            }

            Frames = frames;
        }

        public IReadOnlyList<VideoFrame> Frames { get; }

        public void Dispose()
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    private sealed class CapturingHandler(string modelContent) : HttpMessageHandler
    {
        public string RequestBody { get; private set; } = string.Empty;
        public List<string> RequestBodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            RequestBody = await request.Content!.ReadAsStringAsync(cancellationToken);
            RequestBodies.Add(RequestBody);
            return CreateResponse(modelContent);
        }
    }

    private sealed class QueuedModelHandler(params string[] modelContents) : HttpMessageHandler
    {
        private readonly Queue<string> _modelContents = new(modelContents);

        public int RequestCount { get; private set; }
        public List<string> RequestBodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            RequestCount++;
            RequestBodies.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
            return CreateResponse(_modelContents.Dequeue());
        }
    }

    private sealed class ImageInspectionHandler(string rejectedFrameId) : HttpMessageHandler
    {
        public List<string> RequestBodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var requestBody = await request.Content!.ReadAsStringAsync(cancellationToken);
            RequestBodies.Add(requestBody);
            if (GetSentFrameIds(requestBody).Contains(rejectedFrameId, StringComparer.Ordinal))
            {
                const string responseBody = """
                    {"error":{"code":"data_inspection_failed","param":null,"message":"Input image data may contain inappropriate content.","type":"data_inspection_failed","id":"chatcmpl-inspection-test"}}
                    """;
                return new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent(responseBody, Encoding.UTF8, "application/json")
                };
            }

            var frameId = GetSentFrameIds(requestBody)[0];
            return CreateResponse(CreateVisualModelContent(frameId, "已降级"));
        }
    }

    private static HttpResponseMessage CreateResponse(string modelContent)
    {
        var responseBody = JsonSerializer.Serialize(new
        {
            choices = new[]
            {
                new { message = new { content = modelContent } }
            }
        });
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(responseBody, Encoding.UTF8, "application/json")
        };
    }
}
