using System.IO;
using LingoCaption.Media;
using LingoCaption.Models;
using LingoCaption.Translation;

namespace LingoCaption.Services;

/// <summary>协调本地视频探测、音轨提取、云端转写、总结和文档写入。</summary>
public sealed class VideoSummaryWorkflowController : IAsyncDisposable
{
    private readonly object _stateSync = new();
    private readonly IVideoAudioExtractor _extractor;
    private readonly IVideoFrameExtractor _frameExtractor;
    private readonly IBatchSpeechTranscriptionService _transcription;
    private readonly IVideoSummarizationService _summarization;
    private readonly ISummaryDocumentWriter _writer;

    private VideoSummaryRequest? _request;
    private CancellationTokenSource? _runCancellation;
    private Task<VideoSummaryResult>? _runningTask;
    private VideoSummaryWorkflowState _state = VideoSummaryWorkflowState.Empty;
    private bool _disposed;

    public VideoSummaryWorkflowController(
        IVideoAudioExtractor extractor,
        IVideoFrameExtractor frameExtractor,
        IBatchSpeechTranscriptionService transcription,
        IVideoSummarizationService summarization,
        ISummaryDocumentWriter writer)
    {
        _extractor = extractor;
        _frameExtractor = frameExtractor;
        _transcription = transcription;
        _summarization = summarization;
        _writer = writer;
    }

    public event EventHandler<VideoSummaryProgress>? ProgressChanged;
    public event EventHandler<VideoSummaryStateChangedEventArgs>? StateChanged;

    public VideoSummaryWorkflowState State
    {
        get
        {
            lock (_stateSync)
            {
                return _state;
            }
        }
    }

    public bool IsRunning => State == VideoSummaryWorkflowState.Running;

    public void SetRequest(VideoSummaryRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidateRequest(request);
        lock (_stateSync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_runningTask is not null)
            {
                throw new InvalidOperationException("视频总结任务正在运行，不能更换文件。");
            }

            _request = request;
            _state = VideoSummaryWorkflowState.Ready;
        }

        StateChanged?.Invoke(
            this,
            new VideoSummaryStateChangedEventArgs(VideoSummaryWorkflowState.Ready, "已选择视频"));
    }

    public Task<VideoSummaryResult> StartAsync(CancellationToken cancellationToken = default)
    {
        lock (_stateSync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_runningTask is not null)
            {
                throw new InvalidOperationException("已有视频总结任务正在运行。");
            }

            if (_request is null)
            {
                throw new InvalidOperationException("请先选择视频和报告保存位置。");
            }

            _runCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _state = VideoSummaryWorkflowState.Running;
            _runningTask = RunAsync(_request, _runCancellation.Token);
            return _runningTask;
        }
    }

    public async Task CancelAsync()
    {
        Task<VideoSummaryResult>? task;
        lock (_stateSync)
        {
            _runCancellation?.Cancel();
            task = _runningTask;
        }

        if (task is null)
        {
            return;
        }

        try
        {
            await task;
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
            // 失败状态已由 RunAsync 发布；取消按钮不重复抛出后台失败。
        }
    }

    private async Task<VideoSummaryResult> RunAsync(
        VideoSummaryRequest request,
        CancellationToken cancellationToken)
    {
        PublishState(VideoSummaryWorkflowState.Running, "正在检查视频…");
        PublishProgress(VideoSummaryStage.Validating, "正在检查视频…");
        string? temporaryDirectory = null;
        try
        {
            var media = await _extractor.ProbeAsync(request.InputPath, cancellationToken);
            temporaryDirectory = Path.Combine(
                Path.GetTempPath(),
                "LingoCaption",
                "VideoSummary",
                Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(temporaryDirectory);
            var frameDirectory = Path.Combine(temporaryDirectory, "frames");

            var frameProgress = new Progress<VideoFrameExtractionProgress>(value =>
            {
                var mappedProgress = MapFrameExtractionProgress(value);
                PublishProgress(
                    mappedProgress.Stage,
                    mappedProgress.Message,
                    mappedProgress.Fraction);
            });
            PublishProgress(VideoSummaryStage.ExtractingFrames, "正在分析画面变化…");
            var frames = await _frameExtractor.ExtractFramesAsync(
                request.InputPath,
                media,
                frameDirectory,
                request.SamplingPreset,
                frameProgress,
                cancellationToken);

            IReadOnlyList<TranscriptSegment> segments;
            if (media.AudioStreamIndex is int)
            {
                var audioPath = Path.Combine(temporaryDirectory, "audio.m4a");
                var extractionProgress = new Progress<double>(value => PublishProgress(
                    VideoSummaryStage.ExtractingAudio,
                    $"正在提取音轨… {value:P0}",
                    value));
                PublishProgress(VideoSummaryStage.ExtractingAudio, "正在提取音轨…", 0);
                await _extractor.ExtractAudioAsync(
                    request.InputPath,
                    media,
                    audioPath,
                    extractionProgress,
                    cancellationToken);

                var transcriptionProgress = new Progress<double?>(value =>
                {
                    if (value is null || value > 0.5)
                    {
                        PublishProgress(
                            VideoSummaryStage.Transcribing,
                            "正在等待百炼完成转写…");
                    }
                    else
                    {
                        var uploadFraction = value.Value / 0.5;
                        PublishProgress(
                            VideoSummaryStage.Uploading,
                            $"正在上传临时音频… {uploadFraction:P0}",
                            uploadFraction);
                    }
                });
                PublishProgress(VideoSummaryStage.Uploading, "正在上传临时音频…");
                segments = await _transcription.TranscribeAsync(
                    audioPath,
                    transcriptionProgress,
                    cancellationToken);
            }
            else
            {
                segments = [];
                PublishProgress(VideoSummaryStage.Transcribing, "视频没有音轨，将仅分析画面", 1);
            }

            var summarizationProgress = new Progress<double>(value => PublishProgress(
                VideoSummaryStage.Analyzing,
                $"正在分析画面与语音… {value:P0}",
                value));
            PublishProgress(VideoSummaryStage.Analyzing, "正在分析画面与语音…", 0);
            var document = new VideoSummaryDocument(media, segments, frames);
            var summary = await _summarization.SummarizeAsync(
                document,
                summarizationProgress,
                cancellationToken);

            PublishProgress(VideoSummaryStage.Writing, "正在生成 Markdown 与代表画面…", 0);
            var embeddedFrameCount = await _writer.WriteAsync(
                request.OutputPath,
                document,
                summary,
                cancellationToken);
            PublishProgress(VideoSummaryStage.Writing, "Markdown 与代表画面已生成", 1);

            var result = new VideoSummaryResult(
                Path.GetFullPath(request.OutputPath),
                media,
                summary,
                segments.Count,
                frames.Count,
                embeddedFrameCount);
            PublishState(
                VideoSummaryWorkflowState.Completed,
                $"视频总结已完成，分析 {frames.Count} 帧，报告保留 {embeddedFrameCount} 张代表画面",
                result);
            return result;
        }
        catch (OperationCanceledException)
        {
            PublishState(
                VideoSummaryWorkflowState.Cancelled,
                "任务已取消；已提交的云端转写可能继续运行至临时文件过期");
            throw;
        }
        catch (Exception ex)
        {
            PublishState(VideoSummaryWorkflowState.Failed, ex.Message);
            throw;
        }
        finally
        {
            if (temporaryDirectory is not null)
            {
                TryDeleteTemporaryDirectory(temporaryDirectory);
            }

            lock (_stateSync)
            {
                _runningTask = null;
                _runCancellation?.Dispose();
                _runCancellation = null;
            }
        }
    }

    private void PublishProgress(
        VideoSummaryStage stage,
        string message,
        double? fraction = null)
    {
        ProgressChanged?.Invoke(
            this,
            new VideoSummaryProgress(stage, message, fraction));
    }

    internal static VideoSummaryProgress MapFrameExtractionProgress(
        VideoFrameExtractionProgress progress)
    {
        ArgumentNullException.ThrowIfNull(progress);
        var message = progress.Stage switch
        {
            VideoFrameExtractionStage.Scanning when progress.CandidateCount is int candidateCount
                => $"检测到 {candidateCount} 个变化候选",
            VideoFrameExtractionStage.Scanning => "正在分析画面变化…",
            VideoFrameExtractionStage.Refining
                when progress.CandidateCount is int candidateCount
                    && progress.PlannedFrameCount is int plannedFrameCount
                => $"检测到 {candidateCount} 个变化候选，计划抽取 {plannedFrameCount} 帧",
            VideoFrameExtractionStage.Refining when progress.PlannedFrameCount is int plannedFrameCount
                => $"计划抽取 {plannedFrameCount} 帧",
            VideoFrameExtractionStage.Refining when progress.CandidateCount is int candidateCount
                => $"正在筛选 {candidateCount} 个变化候选…",
            VideoFrameExtractionStage.Refining => "正在筛选稳定关键帧…",
            VideoFrameExtractionStage.Extracting when progress.PlannedFrameCount is int plannedFrameCount
                => $"正在提取 {progress.CompletedFrameCount}/{plannedFrameCount} 张关键帧…",
            VideoFrameExtractionStage.Extracting => "正在提取关键帧…",
            _ => throw new ArgumentOutOfRangeException(nameof(progress))
        };

        return new VideoSummaryProgress(
            VideoSummaryStage.ExtractingFrames,
            message,
            progress.Fraction);
    }

    private void PublishState(
        VideoSummaryWorkflowState state,
        string message,
        VideoSummaryResult? result = null)
    {
        lock (_stateSync)
        {
            _state = state;
        }

        StateChanged?.Invoke(this, new VideoSummaryStateChangedEventArgs(state, message, result));
    }

    private static void ValidateRequest(VideoSummaryRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.InputPath)
            || string.IsNullOrWhiteSpace(request.OutputPath))
        {
            throw new ArgumentException("视频和报告路径不能为空。", nameof(request));
        }

        if (!string.Equals(Path.GetExtension(request.OutputPath), ".md", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("视频总结报告必须保存为 .md 文件。", nameof(request));
        }

        if (string.Equals(
                Path.GetFullPath(request.InputPath),
                Path.GetFullPath(request.OutputPath),
                StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("报告路径不能覆盖源视频。", nameof(request));
        }
    }

    private static void TryDeleteTemporaryDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        lock (_stateSync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        await CancelAsync();
    }
}
