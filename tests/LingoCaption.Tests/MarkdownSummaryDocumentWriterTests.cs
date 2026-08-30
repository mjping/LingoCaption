using LingoCaption.Models;
using LingoCaption.Services;

namespace LingoCaption.Tests;

public sealed class MarkdownSummaryDocumentWriterTests
{
    [Fact]
    public void RenderMarkdown_ContainsFixedSectionsAndEscapedContent()
    {
        var media = new VideoMediaInfo(
            "课程_[一].mp4",
            "mov,mp4",
            TimeSpan.FromSeconds(90),
            2 * 1024 * 1024,
            1);
        var summary = new StructuredVideoSummary(
            "课程 *总结*",
            "这是概述。",
            ["要点一", "要点二"],
            [new SummaryTimelineSection(
                TimeSpan.FromSeconds(5),
                TimeSpan.FromSeconds(65),
                "主题一",
                "章节内容")],
            "这是结论。");

        var markdown = MarkdownSummaryDocumentWriter.RenderMarkdown(media, summary);

        Assert.Contains("# 课程 \\*总结\\*", markdown, StringComparison.Ordinal);
        Assert.Contains("## 处理说明", markdown, StringComparison.Ordinal);
        Assert.Contains("## 内容概述", markdown, StringComparison.Ordinal);
        Assert.Contains("## 核心要点", markdown, StringComparison.Ordinal);
        Assert.Contains("### [00:00:05–00:01:05] 主题一", markdown, StringComparison.Ordinal);
        Assert.Contains("## 结论", markdown, StringComparison.Ordinal);
        Assert.Contains("未分析画面", markdown, StringComparison.Ordinal);
        Assert.Contains("课程\\_\\[一\\].mp4", markdown, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WriteAsync_OverwritesOnlyAfterCompleteTemporaryWrite()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"LingoCaption-Test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var outputPath = Path.Combine(directory, "报告.md");
        try
        {
            await File.WriteAllTextAsync(outputPath, "旧报告");
            var writer = new MarkdownSummaryDocumentWriter();

            await writer.WriteAsync(outputPath, CreateMedia(), CreateSummary());

            var content = await File.ReadAllTextAsync(outputPath);
            Assert.Contains("# 标题", content, StringComparison.Ordinal);
            Assert.DoesNotContain("旧报告", content, StringComparison.Ordinal);
            Assert.Empty(Directory.GetFiles(directory, "*.tmp"));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task WriteAsync_CreatesMissingOutputDirectory()
    {
        var testDirectory = Path.Combine(
            Path.GetTempPath(),
            $"LingoCaption-Test-{Guid.NewGuid():N}");
        var outputDirectory = Path.Combine(testDirectory, "LingoCaption");
        var outputPath = Path.Combine(outputDirectory, "报告.md");
        try
        {
            Assert.False(Directory.Exists(outputDirectory));

            await new MarkdownSummaryDocumentWriter().WriteAsync(
                outputPath,
                CreateMedia(),
                CreateSummary());

            Assert.True(Directory.Exists(outputDirectory));
            Assert.True(File.Exists(outputPath));
        }
        finally
        {
            if (Directory.Exists(testDirectory))
            {
                Directory.Delete(testDirectory, recursive: true);
            }
        }
    }

    [Fact]
    public async Task WriteAsync_PreCancelledTokenPreservesExistingReport()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"LingoCaption-Test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var outputPath = Path.Combine(directory, "报告.md");
        try
        {
            await File.WriteAllTextAsync(outputPath, "旧报告");
            var writer = new MarkdownSummaryDocumentWriter();
            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => writer.WriteAsync(outputPath, CreateMedia(), CreateSummary(), cancellation.Token));

            Assert.Equal("旧报告", await File.ReadAllTextAsync(outputPath));
            Assert.Empty(Directory.GetFiles(directory, "*.tmp"));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static VideoMediaInfo CreateMedia()
    {
        return new VideoMediaInfo("视频.mp4", "mov,mp4", TimeSpan.FromMinutes(1), 100, 1);
    }

    private static StructuredVideoSummary CreateSummary()
    {
        return new StructuredVideoSummary(
            "标题",
            "概述",
            ["要点"],
            [new SummaryTimelineSection(TimeSpan.Zero, TimeSpan.FromSeconds(5), "章节", "内容")],
            "结论");
    }
}
