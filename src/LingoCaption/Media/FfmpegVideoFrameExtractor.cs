using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using LingoCaption.Models;

namespace LingoCaption.Media;

/// <summary>通过低清预扫描、场景检测和视觉去重提取带时间戳的自适应关键帧。</summary>
public sealed class FfmpegVideoFrameExtractor : IVideoFrameExtractor
{
    private const int ScanWidth = 160;
    private const int ScanHeight = 90;
    private const int ScanFrameBytes = ScanWidth * ScanHeight;
    private const int RefinementWidth = 320;
    private const int RefinementHeight = 180;
    private const int RefinementFrameBytes = RefinementWidth * RefinementHeight;
    private const int RefinementBatchSize = 48;
    private const int SceneCandidatesPerBucket = 3;
    private const int MaximumScanErrorCharacters = 4096;
    private const int MaximumDataUriBytes = 20_000_000;
    private const string DataUriPrefix = "data:image/jpeg;base64,";

    private static readonly TimeSpan TimestampDeduplicationDistance =
        TimeSpan.FromMilliseconds(50);

    private readonly string _ffmpegPath;

    public FfmpegVideoFrameExtractor(string? ffmpegDirectory = null)
    {
        var directory = ResolveFfmpegDirectory(ffmpegDirectory);
        _ffmpegPath = Path.Combine(directory, "ffmpeg.exe");
    }

    public async Task<IReadOnlyList<VideoFrame>> ExtractFramesAsync(
        string inputPath,
        VideoMediaInfo media,
        string outputDirectory,
        VideoFrameSamplingPreset preset,
        IProgress<VideoFrameExtractionProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(inputPath);
        ArgumentNullException.ThrowIfNull(media);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputDirectory);
        _ = AdaptiveVideoFrameSelector.GetProfile(preset);
        EnsureToolExists();

        var fullInputPath = Path.GetFullPath(inputPath);
        if (!File.Exists(fullInputPath))
        {
            throw new FileNotFoundException("所选视频文件不存在。", fullInputPath);
        }

        var fullOutputDirectory = Path.GetFullPath(outputDirectory);
        Directory.CreateDirectory(fullOutputDirectory);
        var scanResult = await ScanVideoAsync(
            fullInputPath,
            media,
            preset,
            progress,
            cancellationToken);
        var windowPlans = BuildWindowPlans(media.Duration, scanResult, preset);
        var candidateCount = windowPlans.Sum(window => window.Candidates.Count);
        progress?.Report(new VideoFrameExtractionProgress(
            VideoFrameExtractionStage.Scanning,
            candidateCount,
            Fraction: 1));
        progress?.Report(new VideoFrameExtractionProgress(
            VideoFrameExtractionStage.Refining,
            candidateCount,
            Fraction: candidateCount == 0 ? 1 : 0));

        var selectedWindows = new List<List<AdaptiveVideoFrameSelector.RefinedFrameCandidate>>();
        var refinedCandidateCount = 0;
        for (var windowIndex = 0; windowIndex < windowPlans.Count; windowIndex++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var window = windowPlans[windowIndex];
            var refined = await RefineCandidatesAsync(
                fullInputPath,
                media.VideoStreamIndex,
                fullOutputDirectory,
                windowIndex,
                window,
                cancellationToken);
            var selected = AdaptiveVideoFrameSelector.SelectFrames(refined, preset).ToList();
            if (selected.Count == 0)
            {
                throw new InvalidOperationException(
                    $"无法在 {FormatSeconds(window.Start)}-{FormatSeconds(window.End)} 秒分块中提取有效画面。");
            }

            RemoveCrossWindowDuplicate(selectedWindows.LastOrDefault(), selected, preset);
            selectedWindows.Add(selected);

            refinedCandidateCount += window.Candidates.Count;
            progress?.Report(new VideoFrameExtractionProgress(
                VideoFrameExtractionStage.Refining,
                candidateCount,
                Fraction: candidateCount == 0
                    ? 1
                    : refinedCandidateCount / (double)candidateCount));
        }

        var selectedFrames = selectedWindows
            .SelectMany(window => window)
            .OrderBy(candidate => candidate.Timestamp)
            .ToArray();
        if (selectedFrames.Length == 0)
        {
            throw new InvalidOperationException("无法为所选视频确定有效关键帧。");
        }

        EnsureTemporarySpace(fullOutputDirectory, selectedFrames.Length);
        var outputs = selectedFrames
            .Select((candidate, index) => new PlannedOutput(
                candidate,
                $"frame-{index + 1:D4}",
                Path.Combine(fullOutputDirectory, $"frame-{index + 1:D4}.jpg")))
            .ToArray();
        progress?.Report(new VideoFrameExtractionProgress(
            VideoFrameExtractionStage.Refining,
            candidateCount,
            outputs.Length,
            Fraction: 1));
        progress?.Report(new VideoFrameExtractionProgress(
            VideoFrameExtractionStage.Extracting,
            candidateCount,
            outputs.Length,
            Fraction: 0));

        var completedFrameCount = 0;
        foreach (var windowOutputs in outputs
                     .GroupBy(output => output.Candidate.WindowStart)
                     .OrderBy(group => group.Key))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var batch = windowOutputs.ToArray();
            await ExtractFinalFramesAsync(
                fullInputPath,
                media.VideoStreamIndex,
                windowOutputs.Key,
                batch,
                cancellationToken);
            foreach (var output in batch)
            {
                await EnsureDataUriSizeAsync(
                    fullInputPath,
                    media.VideoStreamIndex,
                    output,
                    cancellationToken);
            }

            completedFrameCount += batch.Length;
            progress?.Report(new VideoFrameExtractionProgress(
                VideoFrameExtractionStage.Extracting,
                candidateCount,
                outputs.Length,
                completedFrameCount,
                completedFrameCount / (double)outputs.Length));
        }

        return outputs
            .Select(output => new VideoFrame(
                output.Id,
                output.Candidate.Timestamp,
                output.Path))
            .ToArray();
    }

    internal static IReadOnlyList<AdaptiveVideoFrameSelector.SceneCandidate> ParseSceneCandidates(
        string output)
    {
        var result = new List<AdaptiveVideoFrameSelector.SceneCandidate>();
        TimeSpan? pendingTimestamp = null;
        foreach (var rawLine in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (TryParseSceneMetadataLine(
                    rawLine,
                    ref pendingTimestamp,
                    out var candidate)
                && candidate is not null)
            {
                result.Add(candidate);
            }
        }

        return result;
    }

    private static bool TryParseSceneMetadataLine(
        string rawLine,
        ref TimeSpan? pendingTimestamp,
        out AdaptiveVideoFrameSelector.SceneCandidate? candidate)
    {
        candidate = null;
        var line = rawLine.Trim();
        var timeMarker = line.IndexOf("pts_time:", StringComparison.Ordinal);
        if (timeMarker >= 0)
        {
            var valueStart = timeMarker + "pts_time:".Length;
            var valueEnd = line.IndexOf(' ', valueStart);
            var value = valueEnd < 0 ? line[valueStart..] : line[valueStart..valueEnd];
            if (double.TryParse(
                    value,
                    NumberStyles.Float,
                    CultureInfo.InvariantCulture,
                    out var seconds)
                && seconds >= 0)
            {
                pendingTimestamp = TimeSpan.FromSeconds(seconds);
            }

            return true;
        }

        const string scorePrefix = "lavfi.scene_score=";
        if (!line.StartsWith(scorePrefix, StringComparison.Ordinal))
        {
            return false;
        }

        if (pendingTimestamp is TimeSpan timestamp
            && double.TryParse(
                line[scorePrefix.Length..],
                NumberStyles.Float,
                CultureInfo.InvariantCulture,
                out var score))
        {
            candidate = new AdaptiveVideoFrameSelector.SceneCandidate(timestamp, score);
        }

        pendingTimestamp = null;
        return true;
    }

    internal static IReadOnlyList<WindowPlan> BuildWindowPlans(
        TimeSpan duration,
        ScanResult scanResult,
        VideoFrameSamplingPreset preset)
    {
        if (duration <= TimeSpan.Zero)
        {
            return [];
        }

        var result = new List<WindowPlan>();
        for (var windowStart = TimeSpan.Zero;
             windowStart < duration;
             windowStart += AdaptiveVideoFrameSelector.WindowDuration)
        {
            var windowEnd = Min(
                windowStart + AdaptiveVideoFrameSelector.WindowDuration,
                duration);
            var candidates = AdaptiveVideoFrameSelector.BuildCandidates(
                windowStart,
                windowEnd,
                scanResult.Samples,
                scanResult.SceneCandidates,
                preset);
            result.Add(new WindowPlan(windowStart, windowEnd, candidates));
        }

        return result;
    }

    internal static IReadOnlyList<TimeSpan> GetRefinementOffsets(
        AdaptiveVideoFrameSelector.FrameCandidateKind kind)
    {
        var eventKinds = AdaptiveVideoFrameSelector.FrameCandidateKind.Change
                         | AdaptiveVideoFrameSelector.FrameCandidateKind.Scene;
        return (kind & eventKinds) == 0
            ? [TimeSpan.Zero, TimeSpan.FromSeconds(0.35)]
            :
            [
                TimeSpan.FromSeconds(0.35),
                TimeSpan.FromSeconds(0.65),
                TimeSpan.FromSeconds(1)
            ];
    }

    private static async Task<SceneScanOutput> ReadSceneOutputAsync(
        StreamReader reader,
        TimeSpan duration,
        VideoFrameSamplingPreset preset,
        CancellationToken cancellationToken)
    {
        var accumulator = new SceneCandidateAccumulator(duration, preset);
        var error = new StringBuilder();
        TimeSpan? pendingTimestamp = null;
        while (await reader.ReadLineAsync(cancellationToken) is { } line)
        {
            if (TryParseSceneMetadataLine(
                    line,
                    ref pendingTimestamp,
                    out var candidate))
            {
                if (candidate is not null)
                {
                    accumulator.Add(candidate);
                }

                continue;
            }

            if (error.Length < MaximumScanErrorCharacters)
            {
                var remaining = MaximumScanErrorCharacters - error.Length;
                error.AppendLine(line[..Math.Min(line.Length, remaining)]);
            }
        }

        return new SceneScanOutput(accumulator.GetCandidates(), error.ToString());
    }

    private async Task<ScanResult> ScanVideoAsync(
        string inputPath,
        VideoMediaInfo media,
        VideoFrameSamplingPreset preset,
        IProgress<VideoFrameExtractionProgress>? progress,
        CancellationToken cancellationToken)
    {
        var sceneFloor = AdaptiveVideoFrameSelector.SceneCandidateFloor.ToString(
            "0.00",
            CultureInfo.InvariantCulture);
        var filter = $"[0:{media.VideoStreamIndex}]setpts=PTS-STARTPTS,split=2[scan][scene];"
                     + "[scan]fps=1/2:start_time=0,scale=160:90,format=gray[scanout];"
                     + $"[scene]scale=320:-2,select='gte(scene,{sceneFloor})',"
                     + "metadata=print:file='pipe\\:2',nullsink";
        var arguments = new[]
        {
            "-nostdin", "-hide_banner", "-v", "error",
            "-i", inputPath,
            "-filter_complex", filter,
            "-map", "[scanout]",
            "-an", "-sn", "-dn",
            "-f", "rawvideo", "-pix_fmt", "gray", "pipe:1"
        };
        using var process = new Process
        {
            StartInfo = CreateStartInfo(_ffmpegPath, arguments, binaryOutput: true)
        };
        if (!process.Start())
        {
            throw new InvalidOperationException("无法启动 FFmpeg 视频预扫描进程。");
        }

        using var cancellationRegistration = cancellationToken.Register(() => KillProcess(process));
        var sceneOutputTask = ReadSceneOutputAsync(
            process.StandardError,
            media.Duration,
            preset,
            cancellationToken);
        var samples = new List<AdaptiveVideoFrameSelector.ScanSample>();
        var expectedFrames = Math.Max(
            1,
            (int)Math.Ceiling(
                media.Duration.TotalSeconds
                / AdaptiveVideoFrameSelector.ScanInterval.TotalSeconds));
        byte[]? previousFrame = null;
        var frameIndex = 0;
        try
        {
            while (true)
            {
                var frame = new byte[ScanFrameBytes];
                if (!await TryReadFrameAsync(
                        process.StandardOutput.BaseStream,
                        frame,
                        cancellationToken))
                {
                    break;
                }

                var timestampTicks = Math.Min(
                    Math.Max(0, media.Duration.Ticks - 1),
                    frameIndex * AdaptiveVideoFrameSelector.ScanInterval.Ticks);
                var timestamp = TimeSpan.FromTicks(timestampTicks);
                var metrics = previousFrame is null
                    ? new VideoFrameAnalysis.ChangeMetrics(0, 0)
                    : VideoFrameAnalysis.ComputeChange(
                        previousFrame,
                        frame,
                        ScanWidth,
                        ScanHeight);
                samples.Add(new AdaptiveVideoFrameSelector.ScanSample(
                    timestamp,
                    metrics.GlobalDifference,
                    metrics.LocalDifference));
                previousFrame = frame;
                frameIndex++;
                progress?.Report(new VideoFrameExtractionProgress(
                    VideoFrameExtractionStage.Scanning,
                    CompletedFrameCount: frameIndex,
                    Fraction: Math.Clamp(frameIndex / (double)expectedFrames, 0, 1)));
            }

            await process.WaitForExitAsync(cancellationToken);
            var sceneOutput = await sceneOutputTask;
            if (process.ExitCode != 0)
            {
                throw CreateMediaException("无法预扫描视频画面", sceneOutput.Error);
            }

            if (samples.Count == 0)
            {
                throw new InvalidOperationException("FFmpeg 未返回可分析的视频画面。");
            }

            progress?.Report(new VideoFrameExtractionProgress(
                VideoFrameExtractionStage.Scanning,
                CompletedFrameCount: frameIndex,
                Fraction: 1));
            return new ScanResult(samples, sceneOutput.Candidates);
        }
        catch
        {
            await TerminateProcessAsync(process);
            try
            {
                await sceneOutputTask;
            }
            catch
            {
            }

            throw;
        }
    }

    private async Task<IReadOnlyList<AdaptiveVideoFrameSelector.RefinedFrameCandidate>>
        RefineCandidatesAsync(
            string inputPath,
            int videoStreamIndex,
            string outputDirectory,
            int windowIndex,
            WindowPlan window,
            CancellationToken cancellationToken)
    {
        var analysisDirectory = Path.Combine(outputDirectory, $"analysis-{windowIndex:D4}");
        Directory.CreateDirectory(analysisDirectory);
        try
        {
            var requests = new List<ThumbnailRequest>();
            for (var candidateIndex = 0; candidateIndex < window.Candidates.Count; candidateIndex++)
            {
                var candidate = window.Candidates[candidateIndex];
                var offsets = GetRefinementOffsets(candidate.Kind);
                var latestTimestamp = Max(
                    window.Start,
                    window.End - TimeSpan.FromMilliseconds(50));
                foreach (var offset in offsets)
                {
                    var timestamp = Min(candidate.Timestamp + offset, latestTimestamp);
                    if (requests.Any(request =>
                            request.CandidateIndex == candidateIndex
                            && (request.Timestamp - timestamp).Duration()
                            < TimestampDeduplicationDistance))
                    {
                        continue;
                    }

                    requests.Add(new ThumbnailRequest(
                        candidateIndex,
                        timestamp,
                        Path.Combine(
                            analysisDirectory,
                            $"candidate-{candidateIndex:D4}-{requests.Count:D4}.gray")));
                }
            }

            foreach (var batch in requests.Chunk(RefinementBatchSize))
            {
                await ExtractGrayThumbnailBatchAsync(
                    inputPath,
                    videoStreamIndex,
                    batch.Min(request => request.Timestamp),
                    batch,
                    cancellationToken);
            }

            var pixelsByRequest = new Dictionary<ThumbnailRequest, byte[]>();
            foreach (var request in requests)
            {
                if (!File.Exists(request.Path))
                {
                    continue;
                }

                var pixels = await File.ReadAllBytesAsync(request.Path, cancellationToken);
                if (pixels.Length != RefinementFrameBytes)
                {
                    continue;
                }

                pixelsByRequest.Add(request, pixels);
            }

            var refined = new List<AdaptiveVideoFrameSelector.RefinedFrameCandidate>();
            for (var candidateIndex = 0; candidateIndex < window.Candidates.Count; candidateIndex++)
            {
                var candidate = window.Candidates[candidateIndex];
                var options = requests
                    .Where(request =>
                        request.CandidateIndex == candidateIndex
                        && pixelsByRequest.ContainsKey(request))
                    .OrderBy(request => request.Timestamp)
                    .Select(request => CreateThumbnailOption(request, pixelsByRequest[request]))
                    .ToArray();
                if (options.Length == 0)
                {
                    continue;
                }

                var minimumSharpness = options.Min(option => option.Quality.Sharpness);
                var maximumSharpness = options.Max(option => option.Quality.Sharpness);
                for (var index = 0; index < options.Length; index++)
                {
                    var neighborIndex = index < options.Length - 1 ? index + 1 : index - 1;
                    var difference = neighborIndex < 0
                        ? 0
                        : VideoFrameAnalysis.ComputeChange(
                            options[index].Pixels,
                            options[neighborIndex].Pixels,
                            RefinementWidth,
                            RefinementHeight).GlobalDifference;
                    options[index] = options[index] with
                    {
                        Stability = 1 - Math.Clamp(difference / 0.15, 0, 1),
                        SharpnessScore = Normalize(
                            options[index].Quality.Sharpness,
                            minimumSharpness,
                            maximumSharpness)
                    };
                }

                var usableOptions = options.Where(option => !option.Quality.IsBlank).ToArray();
                var optionPool = usableOptions.Length > 0 ? usableOptions : options;
                var selected = optionPool
                    .OrderByDescending(option =>
                        0.45 * option.SharpnessScore
                        + 0.35 * option.Stability
                        + 0.20 * ComputeExposureScore(option.Quality))
                    .ThenBy(option => option.Request.Timestamp)
                    .First();
                refined.Add(new AdaptiveVideoFrameSelector.RefinedFrameCandidate(
                    window.Start,
                    window.End,
                    selected.Request.Timestamp,
                    candidate.ChangeScore,
                    candidate.SceneScore,
                    candidate.HasSignificantLocalChange,
                    selected.Quality,
                    selected.Stability,
                    VideoFrameAnalysis.ComputePerceptualHash(
                        selected.Pixels,
                        RefinementWidth,
                        RefinementHeight)));
            }

            return refined;
        }
        finally
        {
            await TryDeleteDirectoryAsync(analysisDirectory);
        }
    }

    private async Task ExtractGrayThumbnailBatchAsync(
        string inputPath,
        int videoStreamIndex,
        TimeSpan seekOrigin,
        IReadOnlyList<ThumbnailRequest> requests,
        CancellationToken cancellationToken)
    {
        var arguments = new List<string>
        {
            "-nostdin", "-hide_banner", "-v", "error", "-y",
            "-ss", FormatSeconds(seekOrigin),
            "-i", inputPath
        };
        foreach (var request in requests)
        {
            arguments.AddRange(
            [
                "-map", $"0:{videoStreamIndex}",
                "-ss", FormatSeconds(request.Timestamp - seekOrigin),
                "-frames:v", "1",
                "-vf", "scale=320:180,format=gray",
                "-f", "rawvideo",
                request.Path
            ]);
        }

        var result = await RunProcessAsync(arguments, cancellationToken);
        if (result.ExitCode != 0)
        {
            throw CreateMediaException("无法分析候选画面质量", result.Error);
        }
    }

    private async Task ExtractFinalFramesAsync(
        string inputPath,
        int videoStreamIndex,
        TimeSpan seekOrigin,
        IReadOnlyList<PlannedOutput> outputs,
        CancellationToken cancellationToken)
    {
        var arguments = new List<string>
        {
            "-nostdin", "-hide_banner", "-v", "error", "-y",
            "-ss", FormatSeconds(seekOrigin),
            "-i", inputPath
        };
        foreach (var output in outputs)
        {
            arguments.AddRange(
            [
                "-map", $"0:{videoStreamIndex}",
                "-ss", FormatSeconds(output.Candidate.Timestamp - seekOrigin),
                "-frames:v", "1",
                "-vf", "scale=1280:720:force_original_aspect_ratio=decrease",
                "-q:v", "3",
                output.Path
            ]);
        }

        var result = await RunProcessAsync(arguments, cancellationToken);
        if (result.ExitCode != 0 || outputs.Any(output => !IsValidJpeg(output.Path)))
        {
            throw CreateMediaException("无法批量提取视频关键帧", result.Error);
        }
    }

    private async Task EnsureDataUriSizeAsync(
        string inputPath,
        int videoStreamIndex,
        PlannedOutput output,
        CancellationToken cancellationToken)
    {
        if (GetDataUriByteCount(new FileInfo(output.Path).Length) <= MaximumDataUriBytes)
        {
            return;
        }

        var arguments = new[]
        {
            "-nostdin", "-hide_banner", "-v", "error", "-y",
            "-ss", FormatSeconds(output.Candidate.Timestamp),
            "-i", inputPath,
            "-map", $"0:{videoStreamIndex}",
            "-frames:v", "1",
            "-vf", "scale=960:540:force_original_aspect_ratio=decrease",
            "-q:v", "5",
            output.Path
        };
        var result = await RunProcessAsync(arguments, cancellationToken);
        if (result.ExitCode != 0
            || !IsValidJpeg(output.Path)
            || GetDataUriByteCount(new FileInfo(output.Path).Length) > MaximumDataUriBytes)
        {
            throw CreateMediaException("关键帧压缩后仍超过模型输入限制", result.Error);
        }
    }

    private async Task<ProcessResult> RunProcessAsync(
        IEnumerable<string> arguments,
        CancellationToken cancellationToken)
    {
        using var process = new Process
        {
            StartInfo = CreateStartInfo(_ffmpegPath, arguments, binaryOutput: false)
        };
        if (!process.Start())
        {
            throw new InvalidOperationException("无法启动 FFmpeg 关键帧提取进程。");
        }

        using var cancellationRegistration = cancellationToken.Register(() => KillProcess(process));
        var outputTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var errorTask = process.StandardError.ReadToEndAsync(cancellationToken);
        try
        {
            await process.WaitForExitAsync(cancellationToken);
            return new ProcessResult(process.ExitCode, await outputTask, await errorTask);
        }
        catch
        {
            await TerminateProcessAsync(process);
            try
            {
                await Task.WhenAll(outputTask, errorTask);
            }
            catch
            {
            }

            throw;
        }
    }

    private static async Task<bool> TryReadFrameAsync(
        Stream stream,
        byte[] buffer,
        CancellationToken cancellationToken)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var bytesRead = await stream.ReadAsync(
                buffer.AsMemory(offset, buffer.Length - offset),
                cancellationToken);
            if (bytesRead == 0)
            {
                if (offset != 0)
                {
                    throw new InvalidOperationException("FFmpeg 返回了不完整的低清扫描帧。");
                }

                return false;
            }

            offset += bytesRead;
        }

        return true;
    }

    private static ProcessStartInfo CreateStartInfo(
        string executablePath,
        IEnumerable<string> arguments,
        bool binaryOutput)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = executablePath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardErrorEncoding = Encoding.UTF8
        };
        if (!binaryOutput)
        {
            startInfo.StandardOutputEncoding = Encoding.UTF8;
        }

        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        return startInfo;
    }

    private static ThumbnailOption CreateThumbnailOption(
        ThumbnailRequest request,
        byte[] pixels)
    {
        return new ThumbnailOption(
            request,
            pixels,
            VideoFrameAnalysis.AnalyzeQuality(pixels, RefinementWidth, RefinementHeight),
            0,
            0);
    }

    internal static void RemoveCrossWindowDuplicate(
        List<AdaptiveVideoFrameSelector.RefinedFrameCandidate>? previous,
        List<AdaptiveVideoFrameSelector.RefinedFrameCandidate> current,
        VideoFrameSamplingPreset preset)
    {
        if (previous is null || previous.Count == 0 || current.Count == 0)
        {
            return;
        }

        var profile = AdaptiveVideoFrameSelector.GetProfile(preset);
        while (current[0].Timestamp - previous[^1].Timestamp < profile.MinimumFrameSeparation)
        {
            if (current.Count > 1)
            {
                current.RemoveAt(0);
            }
            else if (previous.Count > 1)
            {
                previous.RemoveAt(previous.Count - 1);
            }
            else
            {
                var shiftedCurrentTimestamp = previous[^1].Timestamp
                                              + profile.MinimumFrameSeparation;
                var latestCurrentTimestamp = Max(
                    current[0].WindowStart,
                    current[0].WindowEnd - TimeSpan.FromMilliseconds(50));
                if (shiftedCurrentTimestamp <= latestCurrentTimestamp)
                {
                    current[0] = current[0] with { Timestamp = shiftedCurrentTimestamp };
                }
                else
                {
                    var shiftedPreviousTimestamp = current[0].Timestamp
                                                   - profile.MinimumFrameSeparation;
                    if (shiftedPreviousTimestamp >= previous[^1].WindowStart)
                    {
                        previous[^1] = previous[^1] with
                        {
                            Timestamp = shiftedPreviousTimestamp
                        };
                    }
                }

                return;
            }
        }

        if (previous.Count <= 1 || current.Count <= 1)
        {
            return;
        }

        var previousFrame = previous[^1];
        var currentFrame = current[0];
        if (currentFrame.Timestamp - previousFrame.Timestamp > profile.SafeObservationInterval)
        {
            return;
        }

        var hashDistance = VideoFrameAnalysis.HammingDistance(
            previousFrame.PerceptualHash,
            currentFrame.PerceptualHash);
        if (hashDistance <= profile.DuplicateHashDistance
            && !currentFrame.HasSignificantLocalChange)
        {
            current.RemoveAt(0);
        }
    }

    private static void EnsureTemporarySpace(string directory, int frameCount)
    {
        var root = Path.GetPathRoot(directory);
        if (string.IsNullOrWhiteSpace(root) || root.StartsWith("\\\\", StringComparison.Ordinal))
        {
            return;
        }

        var requiredBytes = (long)(frameCount * 512L * 1024 * 1.15)
                            + 64L * 1024 * 1024;
        var drive = new DriveInfo(root);
        if (drive.IsReady && drive.AvailableFreeSpace < requiredBytes)
        {
            throw new IOException("临时磁盘空间不足，无法提取视频关键帧。");
        }
    }

    private static long GetDataUriByteCount(long fileLength)
    {
        var base64Length = 4 * ((fileLength + 2) / 3);
        return Encoding.UTF8.GetByteCount(DataUriPrefix) + base64Length;
    }

    private static bool IsValidJpeg(string path)
    {
        if (!File.Exists(path))
        {
            return false;
        }

        using var stream = File.OpenRead(path);
        if (stream.Length < 4 || stream.ReadByte() != 0xFF || stream.ReadByte() != 0xD8)
        {
            return false;
        }

        stream.Seek(-2, SeekOrigin.End);
        return stream.ReadByte() == 0xFF && stream.ReadByte() == 0xD9;
    }

    private static double Normalize(double value, double minimum, double maximum)
    {
        return maximum - minimum < 0.000_001
            ? 1
            : Math.Clamp((value - minimum) / (maximum - minimum), 0, 1);
    }

    private static double ComputeExposureScore(VideoFrameAnalysis.QualityMetrics quality)
    {
        var centeredBrightness = 1 - Math.Abs(quality.MeanBrightness - 127.5) / 127.5;
        return Math.Clamp(
            centeredBrightness * 0.7 + Math.Clamp(quality.Contrast / 64, 0, 1) * 0.3,
            0,
            1);
    }

    private static string FormatSeconds(TimeSpan timestamp) =>
        timestamp.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture);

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

    private void EnsureToolExists()
    {
        if (!File.Exists(_ffmpegPath))
        {
            throw new InvalidOperationException(
                "缺少 FFmpeg 运行组件。请运行 tools\\Get-FFmpeg.ps1，或设置 LINGOCAPTION_FFMPEG_DIRECTORY。");
        }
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
        catch (System.ComponentModel.Win32Exception)
        {
        }
    }

    private static async Task TerminateProcessAsync(Process process)
    {
        KillProcess(process);
        try
        {
            await process.WaitForExitAsync(CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (InvalidOperationException)
        {
        }
        catch (System.ComponentModel.Win32Exception)
        {
        }
        catch (TimeoutException)
        {
        }
    }

    private static async Task TryDeleteDirectoryAsync(string path)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                if (Directory.Exists(path))
                {
                    Directory.Delete(path, recursive: true);
                }

                return;
            }
            catch (IOException) when (attempt < 2)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(100));
            }
            catch (UnauthorizedAccessException) when (attempt < 2)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(100));
            }
            catch (IOException)
            {
                return;
            }
            catch (UnauthorizedAccessException)
            {
                return;
            }
        }
    }

    private static InvalidOperationException CreateMediaException(string message, string detail)
    {
        var firstLine = detail.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault();
        return new InvalidOperationException(
            string.IsNullOrWhiteSpace(firstLine) ? $"{message}。" : $"{message}：{firstLine}");
    }

    private static TimeSpan Min(TimeSpan left, TimeSpan right) => left <= right ? left : right;

    private static TimeSpan Max(TimeSpan left, TimeSpan right) => left >= right ? left : right;

    internal sealed class SceneCandidateAccumulator
    {
        private readonly TimeSpan _duration;
        private readonly int _bucketCount;
        private readonly Dictionary<(int Window, int Bucket),
            List<AdaptiveVideoFrameSelector.SceneCandidate>> _buckets = new();

        internal SceneCandidateAccumulator(
            TimeSpan duration,
            VideoFrameSamplingPreset preset)
        {
            if (duration <= TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(nameof(duration));
            }

            _duration = duration;
            _bucketCount = AdaptiveVideoFrameSelector.GetProfile(preset).MaximumFramesPerWindow;
        }

        internal void Add(AdaptiveVideoFrameSelector.SceneCandidate candidate)
        {
            if (candidate.Timestamp < TimeSpan.Zero || candidate.Timestamp >= _duration)
            {
                return;
            }

            var windowTicks = AdaptiveVideoFrameSelector.WindowDuration.Ticks;
            var windowIndex = (int)(candidate.Timestamp.Ticks / windowTicks);
            var windowStart = TimeSpan.FromTicks(windowIndex * windowTicks);
            var windowEnd = Min(
                windowStart + AdaptiveVideoFrameSelector.WindowDuration,
                _duration);
            var relativeTicks = candidate.Timestamp.Ticks - windowStart.Ticks;
            var durationTicks = Math.Max(1, (windowEnd - windowStart).Ticks);
            var bucketIndex = (int)Math.Min(
                _bucketCount - 1,
                relativeTicks * _bucketCount / durationTicks);
            var key = (windowIndex, bucketIndex);
            if (!_buckets.TryGetValue(key, out var bucket))
            {
                bucket = [];
                _buckets.Add(key, bucket);
            }

            bucket.Add(candidate);
            bucket.Sort((left, right) =>
            {
                var scoreComparison = right.Score.CompareTo(left.Score);
                return scoreComparison != 0
                    ? scoreComparison
                    : left.Timestamp.CompareTo(right.Timestamp);
            });
            if (bucket.Count > SceneCandidatesPerBucket)
            {
                bucket.RemoveAt(bucket.Count - 1);
            }
        }

        internal IReadOnlyList<AdaptiveVideoFrameSelector.SceneCandidate> GetCandidates()
        {
            return _buckets
                .OrderBy(item => item.Key.Window)
                .ThenBy(item => item.Key.Bucket)
                .SelectMany(item => item.Value)
                .OrderBy(candidate => candidate.Timestamp)
                .ThenByDescending(candidate => candidate.Score)
                .ToArray();
        }
    }

    internal sealed record ScanResult(
        IReadOnlyList<AdaptiveVideoFrameSelector.ScanSample> Samples,
        IReadOnlyList<AdaptiveVideoFrameSelector.SceneCandidate> SceneCandidates);

    private sealed record SceneScanOutput(
        IReadOnlyList<AdaptiveVideoFrameSelector.SceneCandidate> Candidates,
        string Error);

    internal sealed record WindowPlan(
        TimeSpan Start,
        TimeSpan End,
        IReadOnlyList<AdaptiveVideoFrameSelector.FrameCandidate> Candidates);

    private sealed record ThumbnailRequest(int CandidateIndex, TimeSpan Timestamp, string Path);

    private sealed record ThumbnailOption(
        ThumbnailRequest Request,
        byte[] Pixels,
        VideoFrameAnalysis.QualityMetrics Quality,
        double Stability,
        double SharpnessScore);

    private sealed record PlannedOutput(
        AdaptiveVideoFrameSelector.RefinedFrameCandidate Candidate,
        string Id,
        string Path);

    private sealed record ProcessResult(int ExitCode, string Output, string Error);
}
