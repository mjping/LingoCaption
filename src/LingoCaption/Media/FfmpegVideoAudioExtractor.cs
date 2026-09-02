using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using LingoCaption.Models;

namespace LingoCaption.Media;

/// <summary>通过随应用部署的 FFmpeg 探测视频并提取标准化音轨。</summary>
public sealed class FfmpegVideoAudioExtractor : IVideoAudioExtractor
{
    public static readonly TimeSpan MaximumDuration = TimeSpan.FromHours(12);

    private readonly string _ffmpegPath;
    private readonly string _ffprobePath;

    public FfmpegVideoAudioExtractor(string? ffmpegDirectory = null)
    {
        var directory = ResolveFfmpegDirectory(ffmpegDirectory);
        _ffmpegPath = Path.Combine(directory, "ffmpeg.exe");
        _ffprobePath = Path.Combine(directory, "ffprobe.exe");
    }

    public async Task<VideoMediaInfo> ProbeAsync(
        string inputPath,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(inputPath);
        EnsureToolsExist();
        var fullPath = Path.GetFullPath(inputPath);
        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException("所选视频文件不存在。", fullPath);
        }

        var arguments = new[]
        {
            "-v", "error",
            "-show_entries", "format=format_name,duration,size:stream=index,codec_type:stream_disposition=default",
            "-of", "json",
            fullPath
        };
        var result = await RunProcessAsync(_ffprobePath, arguments, cancellationToken);
        if (result.ExitCode != 0)
        {
            throw CreateMediaException("无法读取该视频，请确认文件未损坏且不受 DRM 保护", result.Error);
        }

        return ParseProbeResult(result.Output, fullPath);
    }

    public async Task ExtractAudioAsync(
        string inputPath,
        VideoMediaInfo media,
        string outputPath,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(media);
        if (media.AudioStreamIndex is not int audioStreamIndex)
        {
            throw new InvalidOperationException("所选视频不包含可用音轨。");
        }

        EnsureToolsExist();
        var outputDirectory = Path.GetDirectoryName(Path.GetFullPath(outputPath))
            ?? throw new InvalidOperationException("无法确定临时音频目录。");
        Directory.CreateDirectory(outputDirectory);
        EnsureTemporarySpace(outputDirectory, media.Duration);

        var arguments = new[]
        {
            "-nostdin", "-hide_banner", "-v", "error", "-y",
            "-i", Path.GetFullPath(inputPath),
            "-map", $"0:{audioStreamIndex}",
            "-vn",
            "-af", "aresample=16000:async=1:first_pts=0",
            "-ar", "16000",
            "-ac", "1",
            "-c:a", "aac",
            "-b:a", "64k",
            "-progress", "pipe:1",
            "-nostats",
            Path.GetFullPath(outputPath)
        };

        var startInfo = CreateStartInfo(_ffmpegPath, arguments);
        using var process = new Process { StartInfo = startInfo };
        if (!process.Start())
        {
            throw new InvalidOperationException("无法启动 FFmpeg 音频提取进程。");
        }

        using var cancellationRegistration = cancellationToken.Register(() => KillProcess(process));
        var errorTask = process.StandardError.ReadToEndAsync(cancellationToken);
        try
        {
            while (await process.StandardOutput.ReadLineAsync(cancellationToken) is string line)
            {
                if (TryReadProgress(line, media.Duration, out var fraction))
                {
                    progress?.Report(fraction);
                }
            }

            await process.WaitForExitAsync(cancellationToken);
            var error = await errorTask;
            if (process.ExitCode != 0)
            {
                throw CreateMediaException("无法从视频中提取音轨", error);
            }

            progress?.Report(1);
        }
        catch (OperationCanceledException)
        {
            KillProcess(process);
            throw;
        }
    }

    internal static VideoMediaInfo ParseProbeResult(string json, string inputPath)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (!root.TryGetProperty("format", out var format))
        {
            throw new InvalidOperationException("FFprobe 未返回视频格式信息。");
        }

        var durationText = ReadString(format, "duration");
        if (!double.TryParse(durationText, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)
            || seconds <= 0)
        {
            throw new InvalidOperationException("无法确定视频时长。");
        }

        var duration = TimeSpan.FromSeconds(seconds);
        if (duration > MaximumDuration)
        {
            throw new InvalidOperationException("视频时长不能超过 12 小时。");
        }

        var mediaStreams = root.TryGetProperty("streams", out var streams)
            ? streams.EnumerateArray()
                .Select(stream => new
                {
                    Type = ReadString(stream, "codec_type"),
                    Index = stream.GetProperty("index").GetInt32(),
                    IsDefault = stream.TryGetProperty("disposition", out var disposition)
                                && disposition.TryGetProperty("default", out var isDefault)
                                && isDefault.GetInt32() == 1
                })
                .ToArray()
            : [];
        var videoStreams = mediaStreams.Where(stream => stream.Type == "video").ToArray();
        if (videoStreams.Length == 0)
        {
            throw new InvalidOperationException("所选文件不包含可分析的视频画面。");
        }

        var audioStreams = mediaStreams.Where(stream => stream.Type == "audio").ToArray();
        var selectedVideo = videoStreams.FirstOrDefault(stream => stream.IsDefault) ?? videoStreams[0];
        var selectedAudio = audioStreams.FirstOrDefault(stream => stream.IsDefault)
                            ?? audioStreams.FirstOrDefault();
        var fileInfo = new FileInfo(inputPath);
        return new VideoMediaInfo(
            fileInfo.Name,
            ReadString(format, "format_name"),
            duration,
            fileInfo.Exists ? fileInfo.Length : ReadInt64(format, "size"),
            selectedVideo.Index,
            selectedAudio?.Index);
    }

    internal static bool TryReadProgress(string line, TimeSpan duration, out double fraction)
    {
        fraction = 0;
        var separator = line.IndexOf('=');
        if (separator <= 0 || duration <= TimeSpan.Zero)
        {
            return false;
        }

        var key = line[..separator];
        var value = line[(separator + 1)..];
        if (key == "progress" && value == "end")
        {
            fraction = 1;
            return true;
        }

        if (key != "out_time_us"
            || !long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var microseconds))
        {
            return false;
        }

        fraction = Math.Clamp(microseconds / 1_000_000d / duration.TotalSeconds, 0, 1);
        return true;
    }

    private static string ResolveFfmpegDirectory(string? configuredDirectory)
    {
        if (!string.IsNullOrWhiteSpace(configuredDirectory))
        {
            return Path.GetFullPath(configuredDirectory);
        }

        var environmentDirectory = Environment.GetEnvironmentVariable(
            "LINGOCAPTION_FFMPEG_DIRECTORY");
        return !string.IsNullOrWhiteSpace(environmentDirectory)
            ? Path.GetFullPath(environmentDirectory)
            : Path.Combine(AppContext.BaseDirectory, "ffmpeg");
    }

    private void EnsureToolsExist()
    {
        if (!File.Exists(_ffmpegPath) || !File.Exists(_ffprobePath))
        {
            throw new InvalidOperationException(
                "缺少 FFmpeg 运行组件。请运行 tools\\Get-FFmpeg.ps1，或设置 LINGOCAPTION_FFMPEG_DIRECTORY。");
        }
    }

    private static void EnsureTemporarySpace(string directory, TimeSpan duration)
    {
        var root = Path.GetPathRoot(directory);
        if (string.IsNullOrWhiteSpace(root) || root.StartsWith("\\\\", StringComparison.Ordinal))
        {
            return;
        }

        var requiredBytes = (long)(duration.TotalSeconds * 8_000 * 1.15) + 32L * 1024 * 1024;
        var drive = new DriveInfo(root);
        if (drive.IsReady && drive.AvailableFreeSpace < requiredBytes)
        {
            throw new IOException("临时磁盘空间不足，无法提取视频音轨。");
        }
    }

    private static async Task<ProcessResult> RunProcessAsync(
        string executablePath,
        IEnumerable<string> arguments,
        CancellationToken cancellationToken)
    {
        using var process = new Process { StartInfo = CreateStartInfo(executablePath, arguments) };
        if (!process.Start())
        {
            throw new InvalidOperationException($"无法启动 {Path.GetFileName(executablePath)}。");
        }

        using var cancellationRegistration = cancellationToken.Register(() => KillProcess(process));
        var outputTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var errorTask = process.StandardError.ReadToEndAsync(cancellationToken);
        try
        {
            await process.WaitForExitAsync(cancellationToken);
            return new ProcessResult(process.ExitCode, await outputTask, await errorTask);
        }
        catch (OperationCanceledException)
        {
            KillProcess(process);
            throw;
        }
    }

    private static ProcessStartInfo CreateStartInfo(
        string executablePath,
        IEnumerable<string> arguments)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = executablePath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        return startInfo;
    }

    private static void KillProcess(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (InvalidOperationException)
        {
        }
    }

    private static InvalidOperationException CreateMediaException(string message, string detail)
    {
        var firstLine = detail.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault();
        return new InvalidOperationException(
            string.IsNullOrWhiteSpace(firstLine) ? $"{message}。" : $"{message}：{firstLine}");
    }

    private static string ReadString(JsonElement element, string propertyName)
    {
        return element.TryGetProperty(propertyName, out var value)
            ? value.GetString() ?? string.Empty
            : string.Empty;
    }

    private static long ReadInt64(JsonElement element, string propertyName)
    {
        var value = ReadString(element, propertyName);
        return long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var result)
            ? result
            : 0;
    }

    private sealed record ProcessResult(int ExitCode, string Output, string Error);
}
