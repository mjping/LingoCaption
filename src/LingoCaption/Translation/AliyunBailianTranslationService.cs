using System.Net.WebSockets;
using System.Threading.Channels;
using LingoCaption.Models;

namespace LingoCaption.Translation;

/// <summary>
/// 使用阿里云百炼实时 WebSocket 协议，将 PCM 音频转换为翻译或识别字幕。
/// </summary>
public sealed partial class AliyunBailianTranslationService : ISpeechTranslationService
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
    private readonly Func<AliyunBailianOptions> _providerOptionsAccessor;
    private readonly IRealtimeWebSocketConnectionFactory _connectionFactory;
    private volatile AliyunBailianOptions _activeProviderOptions = new();

    private IRealtimeWebSocketConnection? _socket;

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
        : this(() => providerOptions, new RealtimeWebSocketConnectionFactory())
    {
        ArgumentNullException.ThrowIfNull(providerOptions);
    }

    public AliyunBailianTranslationService(Func<AliyunBailianOptions> providerOptionsAccessor)
        : this(providerOptionsAccessor, new RealtimeWebSocketConnectionFactory())
    {
    }

    internal AliyunBailianTranslationService(
        AliyunBailianOptions providerOptions,
        IRealtimeWebSocketConnectionFactory connectionFactory)
        : this(() => providerOptions, connectionFactory)
    {
        ArgumentNullException.ThrowIfNull(providerOptions);
    }

    internal AliyunBailianTranslationService(
        Func<AliyunBailianOptions> providerOptionsAccessor,
        IRealtimeWebSocketConnectionFactory connectionFactory)
    {
        ArgumentNullException.ThrowIfNull(providerOptionsAccessor);
        _providerOptionsAccessor = providerOptionsAccessor;
        _connectionFactory = connectionFactory;
    }

    public event EventHandler<SubtitleUpdate>? SubtitleUpdated;
    public event EventHandler<string>? StatusChanged;
    public event EventHandler<TranslationSessionStatistics>? StatisticsUpdated;
    public event EventHandler<TranslationSessionInterruptedEventArgs>? SessionInterrupted;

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
            var providerOptions = _providerOptionsAccessor();
            var sessionModel = options.Mode == TranslationSessionOptions.SessionMode.Caption
                ? AsrRealtimeModel
                : providerOptions.Model;
            providerOptions.Validate(sessionModel);
            _activeProviderOptions = providerOptions;
            var vadSilenceDurationMilliseconds = GetVadSilenceDurationMilliseconds(options);
            ResetStatistics(vadSilenceDurationMilliseconds);

            var socket = _connectionFactory.Create(
                providerOptions.ApiKey.Trim(),
                KeepAliveInterval,
                KeepAliveTimeout);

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
                    providerOptions.CreateRealtimeEndpoint(sessionModel),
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
        IRealtimeWebSocketConnection? socket;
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

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        _sendGate.Dispose();
        _lifecycleGate.Dispose();
    }
}
