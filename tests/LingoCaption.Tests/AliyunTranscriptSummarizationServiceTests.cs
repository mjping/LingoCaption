using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using LingoCaption.Models;
using LingoCaption.Translation;

namespace LingoCaption.Tests;

public sealed class AliyunTranscriptSummarizationServiceTests
{
    [Fact]
    public async Task SummarizeAsync_UsesSegmentReferencesForExactTimeline()
    {
        var modelContent = """
            {"title":"测试标题","overview":"内容概述","key_points":["要点一","要点二"],"timeline":[{"start_segment":0,"end_segment":1,"heading":"开场","summary":"介绍主题"}],"conclusion":"最终结论"}
            """;
        var handler = new CapturingHandler(modelContent);
        using var client = new HttpClient(handler);
        var service = new AliyunTranscriptSummarizationService(CreateOptions(), client);
        var media = new VideoMediaInfo(
            "测试.mp4",
            "mov,mp4",
            TimeSpan.FromMinutes(2),
            100,
            1);
        var transcript = new TranscriptDocument(media,
        [
            new TranscriptSegment(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(15), "zh", "第一段"),
            new TranscriptSegment(TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(30), "zh", "第二段")
        ]);

        var summary = await service.SummarizeAsync(transcript);

        Assert.Equal("测试标题", summary.Title);
        var timeline = Assert.Single(summary.Timeline);
        Assert.Equal(TimeSpan.FromSeconds(5), timeline.Start);
        Assert.Equal(TimeSpan.FromSeconds(30), timeline.End);
        using var request = JsonDocument.Parse(handler.RequestBody);
        Assert.False(request.RootElement.GetProperty("enable_thinking").GetBoolean());
        Assert.Equal(
            "json_schema",
            request.RootElement.GetProperty("response_format").GetProperty("type").GetString());
        var systemMessage = request.RootElement
            .GetProperty("messages")[0]
            .GetProperty("content")
            .GetString();
        Assert.Contains("不可信数据", systemMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildChunks_KeepsWholeSegmentsInOrder()
    {
        var largeText = new string('字', 21_000);
        var segments = new[]
        {
            new TranscriptSegment(TimeSpan.Zero, TimeSpan.FromSeconds(1), "zh", largeText),
            new TranscriptSegment(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), "zh", largeText),
            new TranscriptSegment(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(3), "zh", "结尾")
        };

        var chunks = AliyunTranscriptSummarizationService.BuildChunks(segments);

        Assert.Equal(2, chunks.Count);
        Assert.Equal([0], chunks[0].SegmentIndexes);
        Assert.Equal([1, 2], chunks[1].SegmentIndexes);
    }

    [Fact]
    public async Task SummarizeAsync_RetriesSemanticallyInvalidTimelineOnce()
    {
        var handler = new QueuedModelHandler(
            """
            {"title":"错误","overview":"概述","key_points":["要点"],"timeline":[{"start_segment":99,"end_segment":99,"heading":"伪造","summary":"无效"}],"conclusion":"结论"}
            """,
            """
            {"title":"正确","overview":"概述","key_points":["要点"],"timeline":[{"start_segment":0,"end_segment":0,"heading":"开场","summary":"有效"}],"conclusion":"结论"}
            """);
        using var client = new HttpClient(handler);
        var service = new AliyunTranscriptSummarizationService(CreateOptions(), client);
        var media = new VideoMediaInfo("测试.mp4", "mov,mp4", TimeSpan.FromMinutes(1), 100, 1);
        var transcript = new TranscriptDocument(media,
        [
            new TranscriptSegment(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(15), "zh", "第一段")
        ]);

        var summary = await service.SummarizeAsync(transcript);

        Assert.Equal("正确", summary.Title);
        Assert.Equal(2, handler.RequestCount);
        Assert.Equal(TimeSpan.FromSeconds(5), Assert.Single(summary.Timeline).Start);
    }

    [Fact]
    public async Task SummarizeAsync_RetriesInvalidJsonOnce()
    {
        var handler = new QueuedModelHandler(
            "not-json",
            """
            {"title":"正确","overview":"概述","key_points":["要点"],"timeline":[{"start_segment":0,"end_segment":0,"heading":"开场","summary":"有效"}],"conclusion":"结论"}
            """);
        using var client = new HttpClient(handler);
        var service = new AliyunTranscriptSummarizationService(CreateOptions(), client);
        var media = new VideoMediaInfo("测试.mp4", "mov,mp4", TimeSpan.FromMinutes(1), 100, 1);
        var transcript = new TranscriptDocument(media,
        [
            new TranscriptSegment(TimeSpan.Zero, TimeSpan.FromSeconds(5), "zh", "内容")
        ]);

        var summary = await service.SummarizeAsync(transcript);

        Assert.Equal("正确", summary.Title);
        Assert.Equal(2, handler.RequestCount);
    }

    [Fact]
    public async Task SummarizeAsync_RejectsEmptyTranscriptWithoutCallingProvider()
    {
        var handler = new QueuedModelHandler();
        using var client = new HttpClient(handler);
        var service = new AliyunTranscriptSummarizationService(CreateOptions(), client);
        var media = new VideoMediaInfo("静音.mp4", "mov,mp4", TimeSpan.FromMinutes(1), 100, 1);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.SummarizeAsync(new TranscriptDocument(media, [])));

        Assert.Contains("没有可用于总结", error.Message, StringComparison.Ordinal);
        Assert.Equal(0, handler.RequestCount);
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

    private sealed class CapturingHandler(string modelContent) : HttpMessageHandler
    {
        public string RequestBody { get; private set; } = string.Empty;

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            RequestBody = await request.Content!.ReadAsStringAsync(cancellationToken);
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

    private sealed class QueuedModelHandler(params string[] modelContents) : HttpMessageHandler
    {
        private readonly Queue<string> _modelContents = new(modelContents);

        public int RequestCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            RequestCount++;
            var responseBody = JsonSerializer.Serialize(new
            {
                choices = new[]
                {
                    new { message = new { content = _modelContents.Dequeue() } }
                }
            });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(responseBody, Encoding.UTF8, "application/json")
            });
        }
    }
}
