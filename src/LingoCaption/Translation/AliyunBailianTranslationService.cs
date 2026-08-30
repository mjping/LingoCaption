using System.Buffers;
using System.Diagnostics;
using System.IO;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading.Channels;
using LingoCaption.Models;

namespace LingoCaption.Translation;

/// <summary>
/// 使用阿里云百炼实时 WebSocket 协议，将 PCM 音频转换为翻译或识别字幕。
/// </summary>
public sealed class AliyunBailianTranslationService : ISpeechTranslationService
{
    // 捕获端默认约 100 ms 一包；只允许亚秒级排队，避免网络变慢时把字幕拖到数秒之后。
    private const int AudioQueueCapacity = 8;
    private const int MaxRetainedSubtitleSegments = 12;
    private const int TransportStatisticsPublishIntervalMs = 1_000;
    private const int PcmBytesPerSecond = 16_000 * sizeof(short);
    private const int SilentTailSafetyMarginMilliseconds = 200;
    private const string AsrRealtimeModel = "qwen3-asr-flash-realtime";
    private static readonly TimeSpan ConnectionTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan ShutdownTimeout = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan KeepAliveInterval = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan KeepAliveTimeout = TimeSpan.FromSeconds(10);

    // 状态锁保护捕获回调、收包循环和 UI 生命周期操作之间共享的会话引用。
    private readonly object _stateSync = new();
    private readonly object _statisticsSync = new();

    // 启动与停止必须串行，防止两个 WebSocket 会话交叉创建或释放。
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    // ClientWebSocket 只允许一个并发发送操作；音频与会话更新共用此门串行发送。
    private readonly SemaphoreSlim _sendGate = new(1, 1);
    private readonly AliyunBailianOptions _providerOptions;

    private ClientWebSocket? _socket;

    // 捕获回调只负责入队，单独的发送循环负责网络 I/O，避免阻塞音频线程。
    private Channel<byte[]>? _audioChannel;
    private CancellationTokenSource? _sessionCancellation;
    private Task? _sendTask;
    private Task? _sourceLanguageLockTask;
    private Task? _receiveTask;
    private TaskCompletionSource<bool>? _sessionFinished;
    private TaskCompletionSource<bool>? _sourceLanguageLockUpdated;
    private bool _isRunning;
    private int _audioBacklogReported;
    private long _silentTailBudgetBytes;
    private long _remainingSilentTailBytes;

    // 两种协议共用接收循环，并按服务端消息项隔离各语音段的原文与译文。
    private TranslationSessionOptions.SessionMode _sessionMode;
    private bool _requestSourceText;
    private bool _shouldLockDetectedSourceLanguage;
    private bool _sourceLanguageLockStarted;
    private readonly Dictionary<string, SubtitleSegmentState> _subtitleSegments =
        new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _translationItemSegments =
        new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _responseSegments =
        new(StringComparer.Ordinal);
    private readonly Queue<string> _subtitleSegmentOrder = new();
    private long _nextSubtitleSegmentSequence;

    private long _submittedAudioBytes;
    private long _droppedAudioBytes;
    private int _droppedAudioFrameCount;
    private long _suppressedSilentAudioBytes;
    private int _suppressedSilentAudioFrameCount;
    private int _detectedSegmentCount;
    private int _completedSegmentCount;
    private int _failedSegmentCount;
    private int _providerErrorCount;
    private int _vadSilenceDurationMilliseconds;
    private double _totalFirstResultLatencyMilliseconds;
    private int _firstResultLatencySampleCount;
    private double _totalFinalResultLatencyMilliseconds;
    private int _finalResultLatencySampleCount;
    private long _lastTransportStatisticsPublishedTimestamp;

    public AliyunBailianTranslationService(AliyunBailianOptions providerOptions)
    {
        _providerOptions = providerOptions;
    }

    public event EventHandler<SubtitleUpdate>? SubtitleUpdated;
    public event EventHandler<string>? StatusChanged;
    public event EventHandler<TranslationSessionStatistics>? StatisticsUpdated;

    public bool IsRunning
    {
        get
        {
            lock (_stateSync)
            {
                return _isRunning;
            }
        }
    }

    public async Task StartAsync(
        TranslationSessionOptions options,
        CancellationToken cancellationToken = default)
    {
        // 生命周期门内先清理旧会话，使停止后重启与启动失败重试使用同一路径。
        await _lifecycleGate.WaitAsync(cancellationToken);
        try
        {
            await StopCoreAsync();
            ValidateSessionOptions(options);
            var sessionModel = options.Mode == TranslationSessionOptions.SessionMode.Caption
                ? AsrRealtimeModel
                : _providerOptions.Model;
            _providerOptions.Validate(sessionModel);
            var vadSilenceDurationMilliseconds = GetVadSilenceDurationMilliseconds(options);
            ResetStatistics(vadSilenceDurationMilliseconds);

            var socket = new ClientWebSocket();
            socket.Options.KeepAliveInterval = KeepAliveInterval;
            socket.Options.KeepAliveTimeout = KeepAliveTimeout;
            socket.Options.SetRequestHeader(
                "Authorization",
                $"Bearer {_providerOptions.ApiKey.Trim()}");

            var sessionCancellation = new CancellationTokenSource();
            // 异步运行 continuation，避免会话确认逻辑直接占用 WebSocket 收包循环。
            var sessionUpdated = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var sessionFinished = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var audioChannel = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(AudioQueueCapacity)
            {
                // 发送循环可以等待数据，但 PushAudio 使用 TryWrite，队列满时不会阻塞捕获线程。
                FullMode = BoundedChannelFullMode.Wait,
                SingleReader = true,
                SingleWriter = false
            });

            lock (_stateSync)
            {
                _socket = socket;
                _audioChannel = audioChannel;
                _sessionCancellation = sessionCancellation;
                _sessionFinished = sessionFinished;
                _sessionMode = options.Mode;
                _requestSourceText = options.Mode == TranslationSessionOptions.SessionMode.Translation
                    && options.RequestSourceText;
                _shouldLockDetectedSourceLanguage = options.ShouldLockDetectedSourceLanguage;
                _sourceLanguageLockStarted = false;
                _sourceLanguageLockTask = null;
                _sourceLanguageLockUpdated = null;
                _silentTailBudgetBytes = CalculateSilentTailBudgetBytes(
                    vadSilenceDurationMilliseconds);
                _remainingSilentTailBytes = 0;
                ResetSubtitleState();
                _audioBacklogReported = 0;
            }
            PublishStatistics();

            using var connectionTimeout = new CancellationTokenSource(ConnectionTimeout);
            // 用户取消、会话停止和连接超时中的任一条件都应终止启动过程。
            using var startCancellation = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken,
                sessionCancellation.Token,
                connectionTimeout.Token);

            try
            {
                await socket.ConnectAsync(
                    _providerOptions.CreateRealtimeEndpoint(sessionModel),
                    startCancellation.Token);

                // 必须先启动收包循环，才能等待服务端对 session.update 的确认。
                var receiveTask = ReceiveLoopAsync(
                    socket,
                    sessionUpdated,
                    sessionFinished,
                    sessionCancellation.Token);
                lock (_stateSync)
                {
                    _receiveTask = receiveTask;
                }

                await SendJsonAsync(
                    socket,
                    CreateSessionUpdate(options),
                    startCancellation.Token);
                await sessionUpdated.Task.WaitAsync(startCancellation.Token);

                // 会话配置确认后才接受音频，避免服务端按错误格式解析开头数据。
                var sendTask = SendAudioLoopAsync(
                    socket,
                    audioChannel.Reader,
                    sessionCancellation.Token);
                lock (_stateSync)
                {
                    _sendTask = sendTask;
                    _isRunning = true;
                }

                StatusChanged?.Invoke(this, "阿里云百炼实时字幕会话已连接");
            }
            catch (OperationCanceledException ex)
                when (connectionTimeout.IsCancellationRequested
                      && !cancellationToken.IsCancellationRequested)
            {
                await StopCoreAsync();
                throw new InvalidOperationException(
                    "连接阿里云百炼超时，请检查项目配置和网络连接。",
                    ex);
            }
            catch (WebSocketException ex)
            {
                await StopCoreAsync();
                throw new InvalidOperationException(
                    "无法连接阿里云百炼实时字幕服务，请检查项目配置和网络连接。",
                    ex);
            }
            catch
            {
                await StopCoreAsync();
                throw;
            }
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    public void PushAudio(byte[] pcm16Audio)
    {
        if (pcm16Audio.Length == 0)
        {
            return;
        }

        var isSilent = IsPcmSilence(pcm16Audio);
        var suppressAudio = false;
        var queuedAudio = false;
        lock (_stateSync)
        {
            if (!_isRunning)
            {
                return;
            }

            if (isSilent)
            {
                if (_remainingSilentTailBytes <= 0)
                {
                    suppressAudio = true;
                }
                else
                {
                    queuedAudio = _audioChannel is null
                        || _audioChannel.Writer.TryWrite(pcm16Audio);
                    if (queuedAudio)
                    {
                        // 仍需向服务端提供足够的句末静音，让 server_vad 正常完成当前片段。
                        _remainingSilentTailBytes = Math.Max(
                            0,
                            _remainingSilentTailBytes - pcm16Audio.Length);
                    }
                }
            }
            else
            {
                // 任意非零 PCM 都立即恢复上传；仅过滤可以确定为数字静音的长尾。
                _remainingSilentTailBytes = _silentTailBudgetBytes;
                queuedAudio = _audioChannel is null
                    || _audioChannel.Writer.TryWrite(pcm16Audio);
            }
        }

        if (suppressAudio)
        {
            Interlocked.Add(ref _suppressedSilentAudioBytes, pcm16Audio.Length);
            Interlocked.Increment(ref _suppressedSilentAudioFrameCount);
            TryPublishTransportStatistics();
            return;
        }

        Interlocked.Add(ref _submittedAudioBytes, pcm16Audio.Length);

        // 音频回调不能等待网络；队列满时丢弃当前帧，并且每个会话只提示一次。
        if (queuedAudio)
        {
            return;
        }

        Interlocked.Add(ref _droppedAudioBytes, pcm16Audio.Length);
        Interlocked.Increment(ref _droppedAudioFrameCount);
        TryPublishTransportStatistics();
        if (Interlocked.Exchange(ref _audioBacklogReported, 1) == 0)
        {
            StatusChanged?.Invoke(this, "字幕网络发送较慢，已丢弃部分音频以保持实时性");
        }
    }

    public async Task StopAsync()
    {
        await _lifecycleGate.WaitAsync();
        try
        {
            await StopCoreAsync();
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    private async Task StopCoreAsync()
    {
        ClientWebSocket? socket;
        Channel<byte[]>? audioChannel;
        CancellationTokenSource? sessionCancellation;
        Task? sendTask;
        Task? sourceLanguageLockTask;
        Task? receiveTask;
        TaskCompletionSource<bool>? sessionFinished;

        // 锁内只截取引用并停止接收新音频，耗时的网络等待全部在锁外执行。
        lock (_stateSync)
        {
            _isRunning = false;
            socket = _socket;
            audioChannel = _audioChannel;
            sessionCancellation = _sessionCancellation;
            sendTask = _sendTask;
            sourceLanguageLockTask = _sourceLanguageLockTask;
            receiveTask = _receiveTask;
            sessionFinished = _sessionFinished;
            _audioChannel = null;
        }

        if (socket is null)
        {
            return;
        }

        // 完成写端后，发送循环会先排空已经捕获的音频，再发送 session.finish。
        audioChannel?.Writer.TryComplete();
        using var shutdownCancellation = new CancellationTokenSource(ShutdownTimeout);

        try
        {
            if (sourceLanguageLockTask is not null)
            {
                await sourceLanguageLockTask.WaitAsync(shutdownCancellation.Token);
            }

            if (sendTask is not null)
            {
                await sendTask.WaitAsync(shutdownCancellation.Token);
            }

            if (socket.State == WebSocketState.Open)
            {
                await SendJsonAsync(
                    socket,
                    new { event_id = CreateEventId(), type = "session.finish" },
                    shutdownCancellation.Token);

                if (sessionFinished is not null)
                {
                    await sessionFinished.Task.WaitAsync(shutdownCancellation.Token);
                }
            }
        }
        catch (Exception)
        {
            // 远端可能先于本地的优雅关闭流程结束会话，后续 finally 仍会释放资源。
        }
        finally
        {
            sessionCancellation?.Cancel();

            if (receiveTask is not null)
            {
                try
                {
                    await receiveTask;
                }
                catch (Exception)
                {
                    // 会话取消或远端先关闭时，收包任务以异常结束属于预期清理路径。
                }
            }

            FinalizePendingSegments();
            PublishStatistics();

            if (socket.State == WebSocketState.Open)
            {
                using var closeCancellation = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                try
                {
                    await socket.CloseOutputAsync(
                        WebSocketCloseStatus.NormalClosure,
                        "session finished",
                        closeCancellation.Token);
                }
                catch (Exception)
                {
                    // 即使关闭帧发送失败，下方的 Abort/Dispose 仍会释放套接字。
                }
            }

            if (socket.State is not (WebSocketState.Closed or WebSocketState.CloseSent))
            {
                socket.Abort();
            }

            socket.Dispose();
            sessionCancellation?.Dispose();

            lock (_stateSync)
            {
                if (ReferenceEquals(_socket, socket))
                {
                    _socket = null;
                    _sessionCancellation = null;
                    _sendTask = null;
                    _sourceLanguageLockTask = null;
                    _receiveTask = null;
                    _sessionFinished = null;
                    _sourceLanguageLockUpdated = null;
                    _requestSourceText = false;
                    _shouldLockDetectedSourceLanguage = false;
                    _sourceLanguageLockStarted = false;
                    _silentTailBudgetBytes = 0;
                    _remainingSilentTailBytes = 0;
                    ResetSubtitleState();
                }
            }
        }
    }

    private static void ValidateSessionOptions(TranslationSessionOptions options)
    {
        if (!Enum.IsDefined(options.Mode))
        {
            throw new ArgumentException("实时字幕模式无效。", nameof(options));
        }

        if (string.IsNullOrWhiteSpace(options.SourceLanguage))
        {
            throw new ArgumentException("请选择音频语言。", nameof(options));
        }

        if (options.Mode == TranslationSessionOptions.SessionMode.Translation
            && string.IsNullOrWhiteSpace(options.TargetLanguage))
        {
            throw new ArgumentException("请选择目标语言。", nameof(options));
        }

        if (!Enum.IsDefined(options.VoiceActivityDetectionPreset))
        {
            throw new ArgumentException("断句速度设置无效。", nameof(options));
        }
    }

    private static object CreateSessionUpdate(TranslationSessionOptions options)
    {
        var inputAudioTranscription = new Dictionary<string, object?>();
        if (options.Mode == TranslationSessionOptions.SessionMode.Translation)
        {
            // LiveTranslate 默认开启 ASR；显式 null 才能在协议层停止原文输出。
            // 单语自动检测需要首个完整识别事件中的 language，锁定后再按用户设置恢复。
            inputAudioTranscription["model"] = options.RequestSourceText
                || options.ShouldLockDetectedSourceLanguage
                ? AsrRealtimeModel
                : null;
        }

        if (!options.UsesAutomaticSourceLanguage)
        {
            inputAudioTranscription["language"] = options.SourceLanguage;
        }

        var turnDetection = new
        {
            type = "server_vad",
            threshold = 0.2,
            silence_duration_ms = GetVadSilenceDurationMilliseconds(options)
        };

        // 捕获格式、ASR 输入格式和采样率必须同步修改，否则会导致识别速度或音高异常。
        if (options.Mode == TranslationSessionOptions.SessionMode.Caption)
        {
            // Qwen ASR-only 通过端点查询参数选模型，会话中不发送 translation 配置。
            return new
            {
                event_id = CreateEventId(),
                type = "session.update",
                session = new
                {
                    sample_rate = 16_000,
                    input_audio_format = "pcm",
                    input_audio_transcription = inputAudioTranscription,
                    turn_detection = turnDetection
                }
            };
        }

        return new
        {
            event_id = CreateEventId(),
            type = "session.update",
            session = new
            {
                modalities = new[] { "text" },
                sample_rate = 16_000,
                input_audio_format = "pcm",
                input_audio_transcription = inputAudioTranscription,
                turn_detection = turnDetection,
                translation = new
                {
                    language = options.TargetLanguage
                }
            }
        };
    }

    private static object CreateSourceLanguageLockUpdate(
        TranslationSessionOptions.SessionMode mode,
        string language,
        bool requestSourceText)
    {
        var inputAudioTranscription = new Dictionary<string, object?>
        {
            ["language"] = language
        };
        if (mode == TranslationSessionOptions.SessionMode.Translation)
        {
            // 首段检测完成后，关闭为检测而临时启用的 ASR，避免后续原文输出与用量。
            inputAudioTranscription["model"] = requestSourceText
                ? AsrRealtimeModel
                : null;
        }

        return new
        {
            event_id = CreateEventId(),
            type = "session.update",
            session = new
            {
                input_audio_transcription = inputAudioTranscription
            }
        };
    }

    private static int GetVadSilenceDurationMilliseconds(TranslationSessionOptions options)
    {
        return (options.Mode, options.VoiceActivityDetectionPreset) switch
        {
            (TranslationSessionOptions.SessionMode.Translation,
                TranslationSessionOptions.VadPreset.Fast) => 600,
            (TranslationSessionOptions.SessionMode.Translation,
                TranslationSessionOptions.VadPreset.Balanced) => 1_000,
            (TranslationSessionOptions.SessionMode.Translation,
                TranslationSessionOptions.VadPreset.Accurate) => 1_500,
            (TranslationSessionOptions.SessionMode.Caption,
                TranslationSessionOptions.VadPreset.Fast) => 300,
            (TranslationSessionOptions.SessionMode.Caption,
                TranslationSessionOptions.VadPreset.Balanced) => 450,
            (TranslationSessionOptions.SessionMode.Caption,
                TranslationSessionOptions.VadPreset.Accurate) => 800,
            _ => throw new ArgumentOutOfRangeException(
                nameof(options),
                "断句速度设置无效。")
        };
    }

    private static long CalculateSilentTailBudgetBytes(int vadSilenceDurationMilliseconds)
    {
        return (long)PcmBytesPerSecond
            * (vadSilenceDurationMilliseconds + SilentTailSafetyMarginMilliseconds)
            / 1_000;
    }

    private static bool IsPcmSilence(ReadOnlySpan<byte> pcm16Audio)
    {
        foreach (var value in pcm16Audio)
        {
            if (value != 0)
            {
                return false;
            }
        }

        return true;
    }

    private async Task SendAudioLoopAsync(
        ClientWebSocket socket,
        ChannelReader<byte[]> audioReader,
        CancellationToken cancellationToken)
    {
        // 阿里云实时协议通过 JSON 文本消息承载 Base64 编码的 PCM 帧。
        await foreach (var audio in audioReader.ReadAllAsync(cancellationToken))
        {
            await SendJsonAsync(
                socket,
                new
                {
                    event_id = CreateEventId(),
                    type = "input_audio_buffer.append",
                    audio = Convert.ToBase64String(audio)
                },
                cancellationToken);
        }
    }

    private async Task ReceiveLoopAsync(
        ClientWebSocket socket,
        TaskCompletionSource<bool> sessionUpdated,
        TaskCompletionSource<bool> sessionFinished,
        CancellationToken cancellationToken)
    {
        // 池化缓冲区避免长时间会话为每个 WebSocket 分片重复分配接收数组。
        var buffer = ArrayPool<byte>.Shared.Rent(16 * 1024);
        try
        {
            while (!cancellationToken.IsCancellationRequested
                   && socket.State is WebSocketState.Open or WebSocketState.CloseSent)
            {
                using var message = new MemoryStream();
                ValueWebSocketReceiveResult result;
                do
                {
                    // 一个 JSON 事件可能横跨多个 WebSocket 分片，必须拼接到 EndOfMessage。
                    result = await socket.ReceiveAsync(
                        buffer.AsMemory(),
                        cancellationToken);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        sessionFinished.TrySetResult(true);
                        return;
                    }

                    message.Write(buffer, 0, result.Count);
                }
                while (!result.EndOfMessage);

                if (result.MessageType == WebSocketMessageType.Text)
                {
                    HandleServerEvent(
                        message.GetBuffer().AsMemory(0, checked((int)message.Length)),
                        sessionUpdated,
                        sessionFinished);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            sessionUpdated.TrySetCanceled(cancellationToken);
        }
        catch (Exception ex)
        {
            sessionUpdated.TrySetException(ex);
            sessionFinished.TrySetException(ex);
            lock (_stateSync)
            {
                _isRunning = false;
            }

            lock (_statisticsSync)
            {
                _providerErrorCount++;
            }
            FinalizePendingSegments();
            PublishStatistics();
            StatusChanged?.Invoke(this, "阿里云百炼连接已中断");
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private void HandleServerEvent(
        ReadOnlyMemory<byte> json,
        TaskCompletionSource<bool> sessionUpdated,
        TaskCompletionSource<bool> sessionFinished)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (!root.TryGetProperty("type", out var typeElement))
        {
            return;
        }

        switch (typeElement.GetString())
        {
            case "session.updated":
                if (!sessionUpdated.TrySetResult(true))
                {
                    TaskCompletionSource<bool>? sourceLanguageLockUpdated;
                    lock (_stateSync)
                    {
                        sourceLanguageLockUpdated = _sourceLanguageLockUpdated;
                    }

                    sourceLanguageLockUpdated?.TrySetResult(true);
                }
                break;

            case "session.finished":
                FinalizePendingSegments();
                sessionFinished.TrySetResult(true);
                break;

            case "input_audio_buffer.speech_started":
                BeginSubtitleSegment(root);
                break;

            case "input_audio_buffer.speech_stopped":
                MarkSubtitleSegmentStopped(root);
                break;

            case "conversation.item.created":
                RegisterConversationItem(root);
                break;

            case "conversation.item.input_audio_transcription.text":
                var partialTranscriptionSegment = GetInputSubtitleSegment(root);
                if (partialTranscriptionSegment is null)
                {
                    break;
                }

                // 官方协议要求实时预览拼接已确认前缀与待确认尾部；最终事件会再覆盖完整结果。
                var transcriptionPreview = ReadPreviewText(
                    root,
                    out var stableTranscriptionLength);
                if (_sessionMode == TranslationSessionOptions.SessionMode.Caption)
                {
                    partialTranscriptionSegment.PrimaryText = transcriptionPreview;
                    partialTranscriptionSegment.PrimaryStableTextLength =
                        stableTranscriptionLength;
                    partialTranscriptionSegment.PrimaryPredictedStableTextLength =
                        partialTranscriptionSegment.PrimaryHypothesisStabilizer.Observe(
                            transcriptionPreview,
                            stableTranscriptionLength);
                    partialTranscriptionSegment.PrimaryIsFinal = false;
                    RecordFirstResultLatency(partialTranscriptionSegment, transcriptionPreview);
                    PublishSubtitle(partialTranscriptionSegment);
                }
                else if (_requestSourceText)
                {
                    partialTranscriptionSegment.SecondaryText = transcriptionPreview;
                    partialTranscriptionSegment.SecondaryStableTextLength =
                        stableTranscriptionLength;
                    partialTranscriptionSegment.SecondaryPredictedStableTextLength =
                        partialTranscriptionSegment.SecondaryHypothesisStabilizer.Observe(
                            transcriptionPreview,
                            stableTranscriptionLength);
                    partialTranscriptionSegment.SecondaryIsFinal = false;
                    PublishSubtitle(partialTranscriptionSegment);
                }
                break;

            case "conversation.item.input_audio_transcription.completed":
                var completedTranscription = ReadString(root, "transcript");
                TryLockDetectedSourceLanguage(root, completedTranscription);

                var completedTranscriptionSegment = GetInputSubtitleSegment(root);
                if (completedTranscriptionSegment is null)
                {
                    break;
                }

                if (_sessionMode == TranslationSessionOptions.SessionMode.Caption)
                {
                    completedTranscriptionSegment.PrimaryText = completedTranscription;
                    completedTranscriptionSegment.PrimaryStableTextLength =
                        completedTranscription.Length;
                    completedTranscriptionSegment.PrimaryPredictedStableTextLength =
                        completedTranscription.Length;
                    completedTranscriptionSegment.PrimaryHypothesisStabilizer.Reset();
                    completedTranscriptionSegment.PrimaryIsFinal = true;
                    RecordFirstResultLatency(completedTranscriptionSegment, completedTranscription);
                    RecordFinalResultLatency(completedTranscriptionSegment);
                    SetSegmentOutcome(
                        completedTranscriptionSegment,
                        string.IsNullOrWhiteSpace(completedTranscription)
                            ? SegmentOutcome.Failed
                            : SegmentOutcome.Completed);
                    PublishSubtitle(completedTranscriptionSegment);
                }
                else if (_requestSourceText)
                {
                    completedTranscriptionSegment.SecondaryText = completedTranscription;
                    completedTranscriptionSegment.SecondaryStableTextLength =
                        completedTranscription.Length;
                    completedTranscriptionSegment.SecondaryPredictedStableTextLength =
                        completedTranscription.Length;
                    completedTranscriptionSegment.SecondaryHypothesisStabilizer.Reset();
                    completedTranscriptionSegment.SecondaryIsFinal = true;
                    PublishSubtitle(completedTranscriptionSegment);
                }
                break;

            case "response.text.text":
                if (_sessionMode != TranslationSessionOptions.SessionMode.Translation)
                {
                    break;
                }

                var partialTranslationSegment = GetTranslationSubtitleSegment(root);
                if (partialTranslationSegment is null)
                {
                    break;
                }

                partialTranslationSegment.PrimaryText = ReadPreviewText(
                    root,
                    out var stableTranslationLength);
                partialTranslationSegment.PrimaryStableTextLength = stableTranslationLength;
                partialTranslationSegment.PrimaryPredictedStableTextLength =
                    partialTranslationSegment.PrimaryHypothesisStabilizer.Observe(
                        partialTranslationSegment.PrimaryText,
                        stableTranslationLength);
                partialTranslationSegment.PrimaryIsFinal = false;
                RegisterResponseSegment(root, partialTranslationSegment);
                RecordFirstResultLatency(
                    partialTranslationSegment,
                    partialTranslationSegment.PrimaryText);
                PublishSubtitle(partialTranslationSegment);
                break;

            case "response.text.done":
                if (_sessionMode != TranslationSessionOptions.SessionMode.Translation)
                {
                    break;
                }

                var completedTranslationSegment = GetTranslationSubtitleSegment(root);
                if (completedTranslationSegment is null)
                {
                    break;
                }

                completedTranslationSegment.PrimaryText = ReadString(root, "text");
                completedTranslationSegment.PrimaryStableTextLength =
                    completedTranslationSegment.PrimaryText.Length;
                completedTranslationSegment.PrimaryPredictedStableTextLength =
                    completedTranslationSegment.PrimaryText.Length;
                completedTranslationSegment.PrimaryHypothesisStabilizer.Reset();
                completedTranslationSegment.PrimaryIsFinal = true;
                RegisterResponseSegment(root, completedTranslationSegment);
                RecordFirstResultLatency(
                    completedTranslationSegment,
                    completedTranslationSegment.PrimaryText);
                RecordFinalResultLatency(completedTranslationSegment);
                PublishSubtitle(completedTranslationSegment);
                break;

            case "response.done":
                HandleResponseDone(root);
                break;

            case "conversation.item.input_audio_transcription.failed":
                HandleTranscriptionFailure(root);
                StatusChanged?.Invoke(this, "当前语音片段识别失败");
                break;

            case "error":
                var message = root.TryGetProperty("error", out var error)
                    ? ReadString(error, "message")
                    : string.Empty;
                message = SanitizeProviderMessage(message);
                var exception = new InvalidOperationException(
                    string.IsNullOrWhiteSpace(message)
                        ? "阿里云百炼返回未知错误。"
                        : $"阿里云百炼请求失败：{message}");
                lock (_statisticsSync)
                {
                    _providerErrorCount++;
                }
                PublishStatistics();
                if (!sessionUpdated.TrySetException(exception))
                {
                    TaskCompletionSource<bool>? sourceLanguageLockUpdated;
                    lock (_stateSync)
                    {
                        sourceLanguageLockUpdated = _sourceLanguageLockUpdated;
                    }

                    sourceLanguageLockUpdated?.TrySetException(exception);
                }
                StatusChanged?.Invoke(this, exception.Message);
                break;
        }
    }

    private void BeginSubtitleSegment(JsonElement root)
    {
        var inputItemId = ReadString(root, "item_id");
        if (string.IsNullOrWhiteSpace(inputItemId))
        {
            return;
        }

        var segment = GetOrCreateSubtitleSegment(inputItemId);
        if (segment.SpeechStarted)
        {
            return;
        }

        segment.SpeechStarted = true;
        segment.SpeechStartedTimestamp = Stopwatch.GetTimestamp();
        lock (_statisticsSync)
        {
            _detectedSegmentCount++;
        }
        PublishStatistics();
    }

    private void MarkSubtitleSegmentStopped(JsonElement root)
    {
        var inputItemId = ReadString(root, "item_id");
        if (_subtitleSegments.TryGetValue(inputItemId, out var segment))
        {
            segment.SpeechStopped = true;
            segment.SpeechStoppedTimestamp = Stopwatch.GetTimestamp();
        }
    }

    private void TryLockDetectedSourceLanguage(JsonElement root, string transcript)
    {
        var language = ReadString(root, "language");
        if (string.IsNullOrWhiteSpace(transcript) || string.IsNullOrWhiteSpace(language))
        {
            return;
        }

        lock (_stateSync)
        {
            if (!_isRunning
                || !_shouldLockDetectedSourceLanguage
                || _sourceLanguageLockStarted
                || _socket is null
                || _sessionCancellation is null)
            {
                return;
            }

            _sourceLanguageLockStarted = true;
            var sourceLanguageLockUpdated = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            _sourceLanguageLockUpdated = sourceLanguageLockUpdated;
            _sourceLanguageLockTask = LockDetectedSourceLanguageAsync(
                _socket,
                _sessionMode,
                language,
                _requestSourceText,
                sourceLanguageLockUpdated,
                _sessionCancellation.Token);
        }
    }

    private async Task LockDetectedSourceLanguageAsync(
        ClientWebSocket socket,
        TranslationSessionOptions.SessionMode mode,
        string language,
        bool requestSourceText,
        TaskCompletionSource<bool> sourceLanguageLockUpdated,
        CancellationToken cancellationToken)
    {
        using var updateTimeout = new CancellationTokenSource(ConnectionTimeout);
        using var updateCancellation = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            updateTimeout.Token);
        try
        {
            await SendJsonAsync(
                socket,
                CreateSourceLanguageLockUpdate(mode, language, requestSourceText),
                updateCancellation.Token);
            await sourceLanguageLockUpdated.Task.WaitAsync(updateCancellation.Token);

            var reportSuccess = false;
            lock (_stateSync)
            {
                if (ReferenceEquals(_socket, socket) && _isRunning)
                {
                    _shouldLockDetectedSourceLanguage = false;
                    reportSuccess = true;
                }
            }

            if (reportSuccess)
            {
                StatusChanged?.Invoke(this, $"已检测并锁定源语言：{language}");
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // 会话停止时取消待发送的锁定更新属于正常清理路径。
        }
        catch (Exception)
        {
            var retryOnNextSegment = false;
            lock (_stateSync)
            {
                if (ReferenceEquals(_socket, socket) && _isRunning)
                {
                    _sourceLanguageLockStarted = false;
                    retryOnNextSegment = true;
                }
            }

            if (retryOnNextSegment)
            {
                StatusChanged?.Invoke(this, "源语言锁定失败，将在下一段语音后重试");
            }
        }
    }

    private void RegisterConversationItem(JsonElement root)
    {
        if (!root.TryGetProperty("item", out var item))
        {
            return;
        }

        var itemId = ReadString(item, "id");
        var role = ReadString(item, "role");
        if (string.IsNullOrWhiteSpace(itemId))
        {
            return;
        }

        if (string.Equals(role, "user", StringComparison.Ordinal))
        {
            GetOrCreateSubtitleSegment(itemId);
            return;
        }

        if (!string.Equals(role, "assistant", StringComparison.Ordinal))
        {
            return;
        }

        var inputItemId = ReadString(root, "previous_item_id");
        if (string.IsNullOrWhiteSpace(inputItemId))
        {
            return;
        }

        GetOrCreateSubtitleSegment(inputItemId);
        _translationItemSegments[itemId] = inputItemId;
    }

    private SubtitleSegmentState? GetInputSubtitleSegment(JsonElement root)
    {
        var inputItemId = ReadString(root, "item_id");
        return string.IsNullOrWhiteSpace(inputItemId)
            ? null
            : GetOrCreateSubtitleSegment(inputItemId);
    }

    private SubtitleSegmentState? GetTranslationSubtitleSegment(JsonElement root)
    {
        var translationItemId = ReadString(root, "item_id");
        if (string.IsNullOrWhiteSpace(translationItemId)
            || !_translationItemSegments.TryGetValue(translationItemId, out var inputItemId))
        {
            return null;
        }

        return _subtitleSegments.TryGetValue(inputItemId, out var segment)
            ? segment
            : null;
    }

    private void RegisterResponseSegment(JsonElement root, SubtitleSegmentState segment)
    {
        var responseId = ReadString(root, "response_id");
        if (!string.IsNullOrWhiteSpace(responseId))
        {
            _responseSegments[responseId] = segment.Id;
        }
    }

    private void HandleResponseDone(JsonElement root)
    {
        if (_sessionMode != TranslationSessionOptions.SessionMode.Translation
            || !root.TryGetProperty("response", out var response))
        {
            return;
        }

        var responseId = ReadString(response, "id");
        string? segmentId = null;
        if (!string.IsNullOrWhiteSpace(responseId))
        {
            _responseSegments.TryGetValue(responseId, out segmentId);
        }

        if (segmentId is null
            && response.TryGetProperty("output", out var output)
            && output.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in output.EnumerateArray())
            {
                var translationItemId = ReadString(item, "id");
                if (_translationItemSegments.TryGetValue(translationItemId, out segmentId))
                {
                    break;
                }
            }
        }

        if (segmentId is null
            || !_subtitleSegments.TryGetValue(segmentId, out var segment))
        {
            return;
        }

        var responseCompleted = string.Equals(
            ReadString(response, "status"),
            "completed",
            StringComparison.Ordinal);
        var resultCompleted = responseCompleted
            && segment.PrimaryIsFinal
            && !string.IsNullOrWhiteSpace(segment.PrimaryText);
        SetSegmentOutcome(
            segment,
            resultCompleted ? SegmentOutcome.Completed : SegmentOutcome.Failed);
        if (!resultCompleted)
        {
            StatusChanged?.Invoke(this, "当前翻译片段未完整完成");
        }
    }

    private void HandleTranscriptionFailure(JsonElement root)
    {
        var segment = GetInputSubtitleSegment(root);
        if (segment is null)
        {
            return;
        }

        if (_sessionMode == TranslationSessionOptions.SessionMode.Caption)
        {
            segment.PrimaryHypothesisStabilizer.Reset();
            SetSegmentOutcome(segment, SegmentOutcome.Failed);
            return;
        }

        if (_requestSourceText)
        {
            // 原文失败不应阻止已经完成的译文进入最终显示状态。
            segment.SecondaryStableTextLength = segment.SecondaryText.Length;
            segment.SecondaryPredictedStableTextLength = segment.SecondaryText.Length;
            segment.SecondaryHypothesisStabilizer.Reset();
            segment.SecondaryIsFinal = true;
            PublishSubtitle(segment);
        }
    }

    private void RecordFirstResultLatency(SubtitleSegmentState segment, string text)
    {
        if (segment.FirstResultLatencyRecorded
            || segment.SpeechStartedTimestamp == 0
            || string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        segment.FirstResultLatencyRecorded = true;
        var elapsed = Stopwatch.GetElapsedTime(segment.SpeechStartedTimestamp).TotalMilliseconds;
        lock (_statisticsSync)
        {
            _totalFirstResultLatencyMilliseconds += elapsed;
            _firstResultLatencySampleCount++;
        }
        PublishStatistics();
    }

    private void RecordFinalResultLatency(SubtitleSegmentState segment)
    {
        if (segment.FinalResultLatencyRecorded || segment.SpeechStoppedTimestamp == 0)
        {
            return;
        }

        segment.FinalResultLatencyRecorded = true;
        var elapsed = Stopwatch.GetElapsedTime(segment.SpeechStoppedTimestamp).TotalMilliseconds;
        lock (_statisticsSync)
        {
            _totalFinalResultLatencyMilliseconds += elapsed;
            _finalResultLatencySampleCount++;
        }
        PublishStatistics();
    }

    private void SetSegmentOutcome(SubtitleSegmentState segment, SegmentOutcome outcome)
    {
        if (segment.Outcome == outcome)
        {
            return;
        }

        lock (_statisticsSync)
        {
            if (segment.Outcome == SegmentOutcome.Completed)
            {
                _completedSegmentCount--;
            }
            else if (segment.Outcome == SegmentOutcome.Failed)
            {
                _failedSegmentCount--;
            }

            segment.Outcome = outcome;
            if (outcome == SegmentOutcome.Completed)
            {
                _completedSegmentCount++;
            }
            else if (outcome == SegmentOutcome.Failed)
            {
                _failedSegmentCount++;
            }
        }
        PublishStatistics();
    }

    private void FinalizePendingSegments()
    {
        foreach (var segment in _subtitleSegments.Values
                     .Where(segment => segment.SpeechStarted
                                       && segment.Outcome == SegmentOutcome.Pending)
                     .ToArray())
        {
            SetSegmentOutcome(segment, SegmentOutcome.Failed);
        }
    }

    private SubtitleSegmentState GetOrCreateSubtitleSegment(string segmentId)
    {
        if (_subtitleSegments.TryGetValue(segmentId, out var existingSegment))
        {
            return existingSegment;
        }

        var segment = new SubtitleSegmentState(segmentId, ++_nextSubtitleSegmentSequence);
        _subtitleSegments.Add(segmentId, segment);
        _subtitleSegmentOrder.Enqueue(segmentId);
        TrimSubtitleSegments();
        return segment;
    }

    private void TrimSubtitleSegments()
    {
        while (_subtitleSegments.Count > MaxRetainedSubtitleSegments
               && _subtitleSegmentOrder.TryDequeue(out var expiredSegmentId))
        {
            _subtitleSegments.Remove(expiredSegmentId);
            foreach (var translationItemId in _translationItemSegments
                         .Where(entry => string.Equals(
                             entry.Value,
                             expiredSegmentId,
                             StringComparison.Ordinal))
                         .Select(entry => entry.Key)
                         .ToArray())
            {
                _translationItemSegments.Remove(translationItemId);
            }

            foreach (var responseId in _responseSegments
                         .Where(entry => string.Equals(
                             entry.Value,
                             expiredSegmentId,
                             StringComparison.Ordinal))
                         .Select(entry => entry.Key)
                         .ToArray())
            {
                _responseSegments.Remove(responseId);
            }
        }
    }

    private void PublishSubtitle(SubtitleSegmentState segment)
    {
        // 同一语音段的原文和译文到达顺序不固定，因此每次发布该段的完整快照。
        if (string.IsNullOrWhiteSpace(segment.PrimaryText)
            && string.IsNullOrWhiteSpace(segment.SecondaryText))
        {
            return;
        }

        var primaryText = segment.PrimaryText.Trim();
        var secondaryText = segment.SecondaryText.Trim();
        var primaryStableTextLength = GetPublishedStableTextLength(
            segment.PrimaryText,
            segment.PrimaryStableTextLength);
        var secondaryStableTextLength = GetPublishedStableTextLength(
            segment.SecondaryText,
            segment.SecondaryStableTextLength);
        var primaryPredictedStableTextLength = GetPublishedStableTextLength(
            segment.PrimaryText,
            Math.Max(
                segment.PrimaryStableTextLength,
                segment.PrimaryPredictedStableTextLength));
        var secondaryPredictedStableTextLength = GetPublishedStableTextLength(
            segment.SecondaryText,
            Math.Max(
                segment.SecondaryStableTextLength,
                segment.SecondaryPredictedStableTextLength));
        var isFinal = segment.PrimaryIsFinal
            && (!_requestSourceText || segment.SecondaryIsFinal);
        if (string.Equals(primaryText, segment.LastPublishedPrimaryText, StringComparison.Ordinal)
            && string.Equals(
                secondaryText,
                segment.LastPublishedSecondaryText,
                StringComparison.Ordinal)
            && isFinal == segment.LastPublishedIsFinal
            && primaryStableTextLength == segment.LastPublishedPrimaryStableTextLength
            && secondaryStableTextLength == segment.LastPublishedSecondaryStableTextLength
            && primaryPredictedStableTextLength
                == segment.LastPublishedPrimaryPredictedStableTextLength
            && secondaryPredictedStableTextLength
                == segment.LastPublishedSecondaryPredictedStableTextLength)
        {
            return;
        }

        segment.LastPublishedPrimaryText = primaryText;
        segment.LastPublishedSecondaryText = secondaryText;
        segment.LastPublishedIsFinal = isFinal;
        segment.LastPublishedPrimaryStableTextLength = primaryStableTextLength;
        segment.LastPublishedSecondaryStableTextLength = secondaryStableTextLength;
        segment.LastPublishedPrimaryPredictedStableTextLength =
            primaryPredictedStableTextLength;
        segment.LastPublishedSecondaryPredictedStableTextLength =
            secondaryPredictedStableTextLength;
        SubtitleUpdated?.Invoke(
            this,
            new SubtitleUpdate(
                primaryText,
                secondaryText,
                isFinal,
                DateTimeOffset.Now,
                segment.Id,
                segment.Sequence,
                GetSpeechDuration(segment),
                primaryStableTextLength,
                secondaryStableTextLength,
                primaryPredictedStableTextLength,
                secondaryPredictedStableTextLength));
    }

    private static int GetPublishedStableTextLength(string text, int stableTextLength)
    {
        var leadingWhitespaceLength = text.Length - text.TrimStart().Length;
        return Math.Clamp(
            stableTextLength - leadingWhitespaceLength,
            0,
            text.Trim().Length);
    }

    private static TimeSpan? GetSpeechDuration(SubtitleSegmentState segment)
    {
        if (segment.SpeechStartedTimestamp == 0)
        {
            return null;
        }

        var endTimestamp = segment.SpeechStoppedTimestamp == 0
            ? Stopwatch.GetTimestamp()
            : segment.SpeechStoppedTimestamp;
        return endTimestamp <= segment.SpeechStartedTimestamp
            ? null
            : Stopwatch.GetElapsedTime(segment.SpeechStartedTimestamp, endTimestamp);
    }

    private void ResetSubtitleState()
    {
        _subtitleSegments.Clear();
        _translationItemSegments.Clear();
        _responseSegments.Clear();
        _subtitleSegmentOrder.Clear();
        _nextSubtitleSegmentSequence = 0;
    }

    private sealed class SubtitleSegmentState
    {
        public SubtitleSegmentState(string id, long sequence)
        {
            Id = id;
            Sequence = sequence;
        }

        public string Id { get; }
        public long Sequence { get; }
        public string PrimaryText { get; set; } = string.Empty;
        public string SecondaryText { get; set; } = string.Empty;
        public SubtitleHypothesisStabilizer PrimaryHypothesisStabilizer { get; } = new();
        public SubtitleHypothesisStabilizer SecondaryHypothesisStabilizer { get; } = new();
        public int PrimaryStableTextLength { get; set; }
        public int SecondaryStableTextLength { get; set; }
        public int PrimaryPredictedStableTextLength { get; set; }
        public int SecondaryPredictedStableTextLength { get; set; }
        public bool PrimaryIsFinal { get; set; }
        public bool SecondaryIsFinal { get; set; }
        public bool SpeechStarted { get; set; }
        public bool SpeechStopped { get; set; }
        public long SpeechStartedTimestamp { get; set; }
        public long SpeechStoppedTimestamp { get; set; }
        public bool FirstResultLatencyRecorded { get; set; }
        public bool FinalResultLatencyRecorded { get; set; }
        public SegmentOutcome Outcome { get; set; }
        public string LastPublishedPrimaryText { get; set; } = string.Empty;
        public string LastPublishedSecondaryText { get; set; } = string.Empty;
        public bool LastPublishedIsFinal { get; set; }
        public int LastPublishedPrimaryStableTextLength { get; set; } = -1;
        public int LastPublishedSecondaryStableTextLength { get; set; } = -1;
        public int LastPublishedPrimaryPredictedStableTextLength { get; set; } = -1;
        public int LastPublishedSecondaryPredictedStableTextLength { get; set; } = -1;
    }

    private enum SegmentOutcome
    {
        Pending,
        Completed,
        Failed
    }

    private void ResetStatistics(int vadSilenceDurationMilliseconds)
    {
        Interlocked.Exchange(ref _submittedAudioBytes, 0);
        Interlocked.Exchange(ref _droppedAudioBytes, 0);
        Interlocked.Exchange(ref _droppedAudioFrameCount, 0);
        Interlocked.Exchange(ref _suppressedSilentAudioBytes, 0);
        Interlocked.Exchange(ref _suppressedSilentAudioFrameCount, 0);
        lock (_statisticsSync)
        {
            _detectedSegmentCount = 0;
            _completedSegmentCount = 0;
            _failedSegmentCount = 0;
            _providerErrorCount = 0;
            _vadSilenceDurationMilliseconds = vadSilenceDurationMilliseconds;
            _totalFirstResultLatencyMilliseconds = 0;
            _firstResultLatencySampleCount = 0;
            _totalFinalResultLatencyMilliseconds = 0;
            _finalResultLatencySampleCount = 0;
            _lastTransportStatisticsPublishedTimestamp = 0;
        }
    }

    private TranslationSessionStatistics CreateStatisticsSnapshot()
    {
        lock (_statisticsSync)
        {
            return new TranslationSessionStatistics(
                _detectedSegmentCount,
                _completedSegmentCount,
                _failedSegmentCount,
                _providerErrorCount,
                Interlocked.Read(ref _submittedAudioBytes),
                Interlocked.Read(ref _droppedAudioBytes),
                Volatile.Read(ref _droppedAudioFrameCount),
                Interlocked.Read(ref _suppressedSilentAudioBytes),
                Volatile.Read(ref _suppressedSilentAudioFrameCount),
                _vadSilenceDurationMilliseconds,
                _firstResultLatencySampleCount == 0
                    ? null
                    : _totalFirstResultLatencyMilliseconds / _firstResultLatencySampleCount,
                _finalResultLatencySampleCount == 0
                    ? null
                    : _totalFinalResultLatencyMilliseconds / _finalResultLatencySampleCount);
        }
    }

    private void PublishStatistics()
    {
        StatisticsUpdated?.Invoke(this, CreateStatisticsSnapshot());
    }

    private void TryPublishTransportStatistics()
    {
        var now = Stopwatch.GetTimestamp();
        var shouldPublish = false;
        lock (_statisticsSync)
        {
            if (_lastTransportStatisticsPublishedTimestamp == 0
                || Stopwatch.GetElapsedTime(_lastTransportStatisticsPublishedTimestamp, now)
                    >= TimeSpan.FromMilliseconds(TransportStatisticsPublishIntervalMs))
            {
                _lastTransportStatisticsPublishedTimestamp = now;
                shouldPublish = true;
            }
        }

        if (shouldPublish)
        {
            PublishStatistics();
        }
    }

    private string SanitizeProviderMessage(string message)
    {
        foreach (var value in new[] { _providerOptions.ApiKey, _providerOptions.WorkspaceId })
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                message = message.Replace(value.Trim(), "***", StringComparison.OrdinalIgnoreCase);
            }
        }

        return message;
    }

    private static string ReadString(JsonElement element, string propertyName)
    {
        return element.TryGetProperty(propertyName, out var value)
            ? value.GetString() ?? string.Empty
            : string.Empty;
    }

    private static string ReadPreviewText(
        JsonElement element,
        out int stableTextLength)
    {
        var stableText = ReadString(element, "text");
        stableTextLength = stableText.Length;
        return string.Concat(stableText, ReadString(element, "stash"));
    }

    private async Task SendJsonAsync(
        ClientWebSocket socket,
        object payload,
        CancellationToken cancellationToken)
    {
        await _sendGate.WaitAsync(cancellationToken);
        try
        {
            var json = JsonSerializer.SerializeToUtf8Bytes(payload);
            await socket.SendAsync(
                json,
                WebSocketMessageType.Text,
                endOfMessage: true,
                cancellationToken);
        }
        finally
        {
            _sendGate.Release();
        }
    }

    private static string CreateEventId()
    {
        return $"event_{Guid.NewGuid():N}";
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        _sendGate.Dispose();
        _lifecycleGate.Dispose();
    }
}
