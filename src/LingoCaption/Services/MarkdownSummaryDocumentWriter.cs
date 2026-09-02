using System.Globalization;
using System.IO;
using System.Text;
using LingoCaption.Models;

namespace LingoCaption.Services;

/// <summary>将结构化视频总结及其代表画面原子写入 Markdown 报告包。</summary>
public sealed class MarkdownSummaryDocumentWriter : ISummaryDocumentWriter
{
    public async Task<int> WriteAsync(
        string outputPath,
        VideoSummaryDocument document,
        StructuredVideoSummary summary,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(summary);
        var fullPath = Path.GetFullPath(outputPath);
        var directory = Path.GetDirectoryName(fullPath)
            ?? throw new InvalidOperationException("无法确定 Markdown 输出目录。");
        Directory.CreateDirectory(directory);

        var baseName = Path.GetFileNameWithoutExtension(fullPath);
        var assetsDirectoryName = $"{baseName}.assets";
        var finalAssetsDirectory = Path.Combine(directory, assetsDirectoryName);
        if (Directory.Exists(finalAssetsDirectory))
        {
            throw new IOException($"报告资源目录已存在，无法覆盖：{finalAssetsDirectory}");
        }

        var stagingDirectory = Path.Combine(
            directory,
            $".{baseName}.{Guid.NewGuid():N}.tmp");
        var stagingMarkdownPath = Path.Combine(stagingDirectory, Path.GetFileName(fullPath));
        var stagingAssetsDirectory = Path.Combine(stagingDirectory, assetsDirectoryName);
        var committedAssets = false;
        try
        {
            Directory.CreateDirectory(stagingDirectory);
            var frameById = document.Frames.ToDictionary(frame => frame.Id, StringComparer.Ordinal);
            var representativeIds = summary.Timeline
                .Select(section => section.RepresentativeFrameId)
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            var relativeFramePaths = new Dictionary<string, string>(StringComparer.Ordinal);
            if (representativeIds.Length > 0)
            {
                Directory.CreateDirectory(stagingAssetsDirectory);
            }

            for (var index = 0; index < representativeIds.Length; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var frameId = representativeIds[index];
                if (!frameById.TryGetValue(frameId, out var frame))
                {
                    throw new InvalidOperationException($"总结引用了不存在的代表帧：{frameId}");
                }

                if (!File.Exists(frame.FilePath))
                {
                    throw new FileNotFoundException("待写入报告的代表帧不存在。", frame.FilePath);
                }

                var fileName = CreateFrameFileName(frame, index + 1);
                var stagedFramePath = Path.Combine(stagingAssetsDirectory, fileName);
                await CopyFileAsync(frame.FilePath, stagedFramePath, cancellationToken);
                relativeFramePaths.Add(
                    frameId,
                    $"{Uri.EscapeDataString(assetsDirectoryName)}/{Uri.EscapeDataString(fileName)}");
            }

            var markdown = RenderMarkdown(document, summary, relativeFramePaths);
            await File.WriteAllTextAsync(
                stagingMarkdownPath,
                markdown,
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();

            if (representativeIds.Length > 0)
            {
                Directory.Move(stagingAssetsDirectory, finalAssetsDirectory);
                committedAssets = true;
            }

            try
            {
                File.Move(stagingMarkdownPath, fullPath, overwrite: true);
            }
            catch
            {
                if (committedAssets && Directory.Exists(finalAssetsDirectory))
                {
                    Directory.Delete(finalAssetsDirectory, recursive: true);
                    committedAssets = false;
                }

                throw;
            }

            return representativeIds.Length;
        }
        finally
        {
            if (Directory.Exists(stagingDirectory))
            {
                Directory.Delete(stagingDirectory, recursive: true);
            }
        }
    }

    internal static string RenderMarkdown(
        VideoSummaryDocument document,
        StructuredVideoSummary summary,
        IReadOnlyDictionary<string, string> relativeFramePaths)
    {
        var media = document.Media;
        var builder = new StringBuilder();
        builder.Append("# ").AppendLine(EscapeText(summary.Title));
        builder.AppendLine();
        builder.AppendLine("## 处理说明");
        builder.AppendLine();
        builder.AppendLine(
            "> 本报告基于语音转写与稀疏关键帧自动生成；关键帧采样间隙中的瞬时事件可能被遗漏，内容也可能存在识别误差。");
        builder.AppendLine();
        builder.AppendLine("## 视频信息");
        builder.AppendLine();
        builder.Append("- 文件：").AppendLine(EscapeText(media.FileName));
        builder.Append("- 容器：").AppendLine(EscapeText(media.ContainerFormat));
        builder.Append("- 时长：").AppendLine(FormatTime(media.Duration));
        builder.Append("- 文件大小：").AppendLine(FormatFileSize(media.FileSizeBytes));
        builder.Append("- 语音转写片段：").Append(document.Segments.Count)
            .AppendLine(" 个");
        builder.Append("- 分析关键帧：").Append(document.Frames.Count)
            .AppendLine(" 张");
        builder.Append("- 报告代表画面：").Append(relativeFramePaths.Count)
            .AppendLine(" 张");
        builder.AppendLine();
        builder.AppendLine("## 内容概述");
        builder.AppendLine();
        builder.AppendLine(EscapeText(summary.Overview));
        builder.AppendLine();
        builder.AppendLine("## 核心要点");
        builder.AppendLine();
        foreach (var point in summary.KeyPoints)
        {
            builder.Append("- ").AppendLine(EscapeText(point));
        }

        builder.AppendLine();
        builder.AppendLine("## 章节时间轴");
        builder.AppendLine();
        foreach (var section in summary.Timeline)
        {
            builder.Append("### ")
                .Append('[')
                .Append(FormatSectionTime(section))
                .Append("] ")
                .AppendLine(EscapeText(section.Heading));
            builder.AppendLine();
            builder.AppendLine(EscapeText(section.Summary));
            if (relativeFramePaths.TryGetValue(section.RepresentativeFrameId, out var relativePath))
            {
                builder.AppendLine();
                builder.Append("![代表画面 ")
                    .Append(FormatTime(section.Start))
                    .Append("](")
                    .Append(relativePath)
                    .AppendLine(")");
            }

            builder.AppendLine();
        }

        builder.AppendLine("## 结论");
        builder.AppendLine();
        builder.AppendLine(EscapeText(summary.Conclusion));
        return builder.ToString();
    }

    private static async Task CopyFileAsync(
        string sourcePath,
        string destinationPath,
        CancellationToken cancellationToken)
    {
        await using var source = new FileStream(
            sourcePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            81920,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        await using var destination = new FileStream(
            destinationPath,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            81920,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        await source.CopyToAsync(destination, cancellationToken);
    }

    private static string CreateFrameFileName(VideoFrame frame, int sequence)
    {
        var safeId = new string(frame.Id
            .Select(value => char.IsAsciiLetterOrDigit(value) || value is '-' or '_' ? value : '-')
            .ToArray());
        return string.Create(
            CultureInfo.InvariantCulture,
            $"{(int)frame.Timestamp.TotalHours:00}-{frame.Timestamp.Minutes:00}-{frame.Timestamp.Seconds:00}-{frame.Timestamp.Milliseconds:000}-{sequence:D2}-{safeId}.jpg");
    }

    private static string FormatSectionTime(SummaryTimelineSection section)
    {
        return section.Start == section.End
            ? FormatTime(section.Start)
            : $"{FormatTime(section.Start)}–{FormatTime(section.End)}";
    }

    private static string EscapeText(string value)
    {
        return value.Trim()
            .Replace("\r", " ", StringComparison.Ordinal)
            .Replace("\n", " ", StringComparison.Ordinal)
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("`", "\\`", StringComparison.Ordinal)
            .Replace("*", "\\*", StringComparison.Ordinal)
            .Replace("_", "\\_", StringComparison.Ordinal)
            .Replace("[", "\\[", StringComparison.Ordinal)
            .Replace("]", "\\]", StringComparison.Ordinal)
            .Replace("|", "\\|", StringComparison.Ordinal);
    }

    private static string FormatTime(TimeSpan value)
    {
        return string.Create(
            CultureInfo.InvariantCulture,
            $"{(int)value.TotalHours:00}:{value.Minutes:00}:{value.Seconds:00}");
    }

    private static string FormatFileSize(long bytes)
    {
        return bytes >= 1024L * 1024 * 1024
            ? $"{bytes / (1024d * 1024 * 1024):0.00} GB"
            : $"{bytes / (1024d * 1024):0.00} MB";
    }
}
