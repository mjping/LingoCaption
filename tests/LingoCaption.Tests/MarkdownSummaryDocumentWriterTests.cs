using LingoCaption.Models;
using LingoCaption.Services;

namespace LingoCaption.Tests;

public sealed class MarkdownSummaryDocumentWriterTests
{
    [Fact]
    public void RenderMarkdown_IncludesMultimodalNoticeStatisticsAndRepresentativeFrame()
    {
        var document = new VideoSummaryDocument(
            CreateMedia(),
            [new TranscriptSegment(TimeSpan.Zero, TimeSpan.FromSeconds(5), "zh", "内容")],
            [new VideoFrame("frame-0001", TimeSpan.FromSeconds(5), "unused.jpg")]);
        var summary = new StructuredVideoSummary(
            "课程 *总结*",
            "概述",
            ["要点"],
            [
                new SummaryTimelineSection(
                    TimeSpan.FromSeconds(5),
                    TimeSpan.FromSeconds(5),
                    "章节",
                    "内容",
                    "frame-0001")
            ],
            "结论");

        var markdown = MarkdownSummaryDocumentWriter.RenderMarkdown(
            document,
            summary,
            new Dictionary<string, string>
            {
                ["frame-0001"] = "video.assets/00-00-05-frame-0001.jpg"
            });

        Assert.Contains("# 课程 \\*总结\\*", markdown, StringComparison.Ordinal);
        Assert.Contains("语音转写与稀疏关键帧", markdown, StringComparison.Ordinal);
        Assert.Contains("- 语音转写片段：1 个", markdown, StringComparison.Ordinal);
        Assert.Contains("- 分析关键帧：1 张", markdown, StringComparison.Ordinal);
        Assert.Contains("### [00:00:05] 章节", markdown, StringComparison.Ordinal);
        Assert.Contains("![代表画面 00:00:05](video.assets/", markdown, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WriteAsync_CopiesOnlyDistinctReferencedFrames()
    {
        var directory = CreateTemporaryDirectory();
        try
        {
            var firstPath = Path.Combine(directory, "source-1.jpg");
            var unusedPath = Path.Combine(directory, "source-2.jpg");
            await File.WriteAllBytesAsync(firstPath, [1, 2, 3]);
            await File.WriteAllBytesAsync(unusedPath, [4, 5, 6]);
            var document = new VideoSummaryDocument(
                CreateMedia(),
                [],
                [
                    new VideoFrame("frame-0001", TimeSpan.FromSeconds(5), firstPath),
                    new VideoFrame("frame-0002", TimeSpan.FromSeconds(10), unusedPath)
                ]);
            var summary = new StructuredVideoSummary(
                "标题",
                "概述",
                ["要点"],
                [
                    new SummaryTimelineSection(
                        TimeSpan.FromSeconds(5),
                        TimeSpan.FromSeconds(5),
                        "一",
                        "内容",
                        "frame-0001"),
                    new SummaryTimelineSection(
                        TimeSpan.FromSeconds(5),
                        TimeSpan.FromSeconds(5),
                        "二",
                        "内容",
                        "frame-0001")
                ],
                "结论");
            var outputPath = Path.Combine(directory, "视频 总结.md");

            var count = await new MarkdownSummaryDocumentWriter().WriteAsync(
                outputPath,
                document,
                summary);

            Assert.Equal(1, count);
            Assert.True(File.Exists(outputPath));
            var assets = Path.Combine(directory, "视频 总结.assets");
            var asset = Assert.Single(Directory.GetFiles(assets));
            Assert.Equal([1, 2, 3], await File.ReadAllBytesAsync(asset));
            var markdown = await File.ReadAllTextAsync(outputPath);
            Assert.Contains("%E8%A7%86%E9%A2%91%20%E6%80%BB%E7%BB%93.assets/", markdown, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task WriteAsync_RejectsExistingAssetsDirectoryWithoutOverwritingIt()
    {
        var directory = CreateTemporaryDirectory();
        try
        {
            var framePath = Path.Combine(directory, "frame.jpg");
            await File.WriteAllBytesAsync(framePath, [1]);
            var assetsPath = Path.Combine(directory, "report.assets");
            Directory.CreateDirectory(assetsPath);
            var sentinel = Path.Combine(assetsPath, "keep.txt");
            await File.WriteAllTextAsync(sentinel, "keep");

            var error = await Assert.ThrowsAsync<IOException>(() =>
                new MarkdownSummaryDocumentWriter().WriteAsync(
                    Path.Combine(directory, "report.md"),
                    CreateDocument(framePath),
                    CreateSummary()));

            Assert.Contains("资源目录已存在", error.Message, StringComparison.Ordinal);
            Assert.Equal("keep", await File.ReadAllTextAsync(sentinel));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task WriteAsync_RollsBackAssetsWhenMarkdownCommitFails()
    {
        var directory = CreateTemporaryDirectory();
        try
        {
            var framePath = Path.Combine(directory, "frame.jpg");
            await File.WriteAllBytesAsync(framePath, [1]);
            var invalidOutputPath = Path.Combine(directory, "report.md");
            Directory.CreateDirectory(invalidOutputPath);

            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                new MarkdownSummaryDocumentWriter().WriteAsync(
                    invalidOutputPath,
                    CreateDocument(framePath),
                    CreateSummary()));

            Assert.False(Directory.Exists(Path.Combine(directory, "report.assets")));
            Assert.Empty(Directory.GetDirectories(directory, ".report.*.tmp"));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task WriteAsync_CancellationLeavesNoOutputOrAssets()
    {
        var directory = CreateTemporaryDirectory();
        try
        {
            var framePath = Path.Combine(directory, "frame.jpg");
            await File.WriteAllBytesAsync(framePath, new byte[1024]);
            var outputPath = Path.Combine(directory, "cancelled.md");
            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                new MarkdownSummaryDocumentWriter().WriteAsync(
                    outputPath,
                    CreateDocument(framePath),
                    CreateSummary(),
                    cancellation.Token));

            Assert.False(File.Exists(outputPath));
            Assert.False(Directory.Exists(Path.Combine(directory, "cancelled.assets")));
            Assert.Empty(Directory.GetDirectories(directory, ".cancelled.*.tmp"));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static VideoSummaryDocument CreateDocument(string framePath)
    {
        return new VideoSummaryDocument(
            CreateMedia(),
            [],
            [new VideoFrame("frame-0001", TimeSpan.FromSeconds(5), framePath)]);
    }

    private static VideoMediaInfo CreateMedia()
    {
        return new VideoMediaInfo(
            "视频.mp4",
            "mov,mp4",
            TimeSpan.FromMinutes(1),
            100,
            0,
            1);
    }

    private static StructuredVideoSummary CreateSummary()
    {
        return new StructuredVideoSummary(
            "标题",
            "概述",
            ["要点"],
            [
                new SummaryTimelineSection(
                    TimeSpan.FromSeconds(5),
                    TimeSpan.FromSeconds(5),
                    "章节",
                    "内容",
                    "frame-0001")
            ],
            "结论");
    }

    private static string CreateTemporaryDirectory()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"LingoCaptionWriter-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        return directory;
    }
}
