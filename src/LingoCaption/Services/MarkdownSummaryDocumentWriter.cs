using System.Globalization;
using System.IO;
using System.Text;
using LingoCaption.Models;

namespace LingoCaption.Services;

/// <summary>将结构化视频总结原子写入 UTF-8 Markdown 文件。</summary>
public sealed class MarkdownSummaryDocumentWriter : ISummaryDocumentWriter
{
    public async Task WriteAsync(
        string outputPath,
        VideoMediaInfo media,
        StructuredVideoSummary summary,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);
        ArgumentNullException.ThrowIfNull(media);
        ArgumentNullException.ThrowIfNull(summary);
        var fullPath = Path.GetFullPath(outputPath);
        var directory = Path.GetDirectoryName(fullPath)
            ?? throw new InvalidOperationException("无法确定 Markdown 输出目录。");
        Directory.CreateDirectory(directory);
        var temporaryPath = Path.Combine(
            directory,
            $".{Path.GetFileName(fullPath)}.{Guid.NewGuid():N}.tmp");

        try
        {
            var markdown = RenderMarkdown(media, summary);
            await File.WriteAllTextAsync(
                temporaryPath,
                markdown,
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporaryPath, fullPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporaryPath))
            {
                File.Delete(temporaryPath);
            }
        }
    }

    internal static string RenderMarkdown(
        VideoMediaInfo media,
        StructuredVideoSummary summary)
    {
        var builder = new StringBuilder();
        builder.Append("# ").AppendLine(EscapeText(summary.Title));
        builder.AppendLine();
        builder.AppendLine("## 处理说明");
        builder.AppendLine();
        builder.AppendLine("> 本报告仅基于视频音轨自动识别生成，未分析画面，可能存在识别误差。");
        builder.AppendLine();
        builder.AppendLine("## 视频信息");
        builder.AppendLine();
        builder.Append("- 文件：").AppendLine(EscapeText(media.FileName));
        builder.Append("- 容器：").AppendLine(EscapeText(media.ContainerFormat));
        builder.Append("- 时长：").AppendLine(FormatTime(media.Duration));
        builder.Append("- 文件大小：").AppendLine(FormatFileSize(media.FileSizeBytes));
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
                .Append(FormatTime(section.Start))
                .Append("–")
                .Append(FormatTime(section.End))
                .Append("] ")
                .AppendLine(EscapeText(section.Heading));
            builder.AppendLine();
            builder.AppendLine(EscapeText(section.Summary));
            builder.AppendLine();
        }

        builder.AppendLine("## 结论");
        builder.AppendLine();
        builder.AppendLine(EscapeText(summary.Conclusion));
        return builder.ToString();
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
