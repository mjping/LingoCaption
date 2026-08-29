using System.Buffers;
using System.IO;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading.Channels;
using LingoCaption.Models;

namespace LingoCaption.Translation;

/// <summary>
/// 使用阿里云百炼实时 WebSocket 协议，将 PCM 音频转换为流式原文和译文。
/// </summary>
public sealed class AliyunBailianTranslationService : ISpeechTranslationService
{
    // 有界队列限制网络变慢时的内存占用；写满后优先保持实时性而不是积压旧音频。
    private const int AudioQueueCapacity = 128;
    private static readonly TimeSpan ConnectionTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan ShutdownTimeout = TimeSpan.FromSeconds(8);

    // 状态锁保护捕获回调、收包循环和 UI 生命周期操作之间共享的会话引用。
    private readonly object _stateSync = new();

    // 启动与停止必须串行，防止两个 WebSocket 会话交叉创建或释放。
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private readonly AliyunBailianOptions _providerOptions;

    private ClientWebSocket? _socket;

    // 捕获回调只负责入队，单独的发送循环负责网络 I/O，避免阻塞音频线程。
    private Channel<byte[]>? _audioChannel;
    private CancellationTokenSource? _sessionCancellation;
    private Task? _sendTask;
    private Task? _receiveTask;
    private TaskCompletionSource<bool>? _sessionFinished;
    private bool _isRunning;
    private int _audioBacklogReported;

    // 服务端分开发送识别与翻译事件，此处保存同一语音片段的最新双语快照。
    private string _sourceText = string.Empty;
    private string _translatedText = string.Empty;
    private bool _translationIsFinal;

    public AliyunBailianTranslationService(AliyunBailianOptions providerOptions)
    {
        _providerOptions = providerOptions;
    }

    public event EventHandler<SubtitleUpdate>? SubtitleUpdated;
    public event EventHandler<string>? StatusChanged;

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
            _providerOptions.Validate();
            ValidateSessionOptions(options);

            var socket = new ClientWebSocket();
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
                _sourceText = string.Empty;
                _translatedText = string.Empty;
                _translationIsFinal = false;
                _audioBacklogReported = 0;
            }

            using var connectionTimeout = new CancellationTokenSource(ConnectionTimeout);
            // 用户取消、会话停止和连接超时中的任一条件都应终止启动过程。
            using var startCancellation = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken,
                sessionCancellation.Token,
                connectionTimeout.Token);

            try
            {
                await socket.ConnectAsync(
                    _providerOptions.CreateRealtimeEndpoint(),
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

                StatusChanged?.Invoke(this, "阿里云百炼翻译会话已连接");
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
                    "无法连接阿里云百炼实时翻译服务，请检查项目配置和网络连接。",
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

        Channel<byte[]>? channel;
        lock (_stateSync)
        {
            if (!_isRunning)
            {
                return;
            }

            channel = _audioChannel;
        }

        // 音频回调不能等待网络；队列满时丢弃当前帧，并且每个会话只提示一次。
        if (channel is not null && !channel.Writer.TryWrite(pcm16Audio)
            && Interlocked.Exchange(ref _audioBacklogReported, 1) == 0)
        {
            StatusChanged?.Invoke(this, "翻译网络发送较慢，已丢弃部分音频以保持实时性");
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
                    _receiveTask = null;
                    _sessionFinished = null;
                    _sourceText = string.Empty;
                    _translatedText = string.Empty;
                    _translationIsFinal = false;
                }
            }
        }
    }

    private static void ValidateSessionOptions(TranslationSessionOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.SourceLanguage))
        {
            throw new ArgumentException("请选择视频语言。", nameof(options));
        }

        if (string.IsNullOrWhiteSpace(options.TargetLanguage))
        {
            throw new ArgumentException("请选择字幕语言。", nameof(options));
        }
    }

    private static object CreateSessionUpdate(TranslationSessionOptions options)
    {
        var inputAudioTranscription = new Dictionary<string, string>
        {
            ["model"] = "qwen3-asr-flash-realtime"
        };
        if (!string.Equals(
                options.SourceLanguage,
                TranslationSessionOptions.AutoDetectSourceLanguageCode,
                StringComparison.OrdinalIgnoreCase))
        {
            inputAudioTranscription["language"] = options.SourceLanguage;
        }

        // 捕获格式、ASR 输入格式和采样率必须同步修改，否则会导致识别速度或音高异常。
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
                turn_detection = new
                {
                    type = "server_vad",
                    threshold = 0.2,
                    silence_duration_ms = 500
                },
                translation = new
                {
                    language = options.TargetLanguage
                }
            }
        };
    }

    private static async Task SendAudioLoopAsync(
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
                sessionUpdated.TrySetResult(true);
                break;

            case "session.finished":
                sessionFinished.TrySetResult(true);
                break;

            case "input_audio_buffer.speech_started":
                // 服务端 VAD 检测到新语音段时清除上一段的双语聚合状态。
                _sourceText = string.Empty;
                _translatedText = string.Empty;
                _translationIsFinal = false;
                break;

            case "conversation.item.input_audio_transcription.text":
                // text 是当前稳定内容，stash 是仍可能被后续事件修订的尾部内容。
                _sourceText = ReadString(root, "text") + ReadString(root, "stash");
                PublishSubtitle(_translationIsFinal);
                break;

            case "conversation.item.input_audio_transcription.completed":
                _sourceText = ReadString(root, "transcript");
                PublishSubtitle(_translationIsFinal);
                break;

            case "response.text.text":
                // 局部译文立即发布以降低视觉延迟，最终事件会再次覆盖完整文本。
                _translatedText = ReadString(root, "text") + ReadString(root, "stash");
                _translationIsFinal = false;
                PublishSubtitle(isFinal: false);
                break;

            case "response.text.done":
                _translatedText = ReadString(root, "text");
                _translationIsFinal = true;
                PublishSubtitle(isFinal: true);
                break;

            case "conversation.item.input_audio_transcription.failed":
                StatusChanged?.Invoke(this, "当前语音片段识别失败");
                break;

            case "error":
                var message = root.TryGetProperty("error", out var error)
                    ? ReadString(error, "message")
                    : string.Empty;
                var exception = new InvalidOperationException(
                    string.IsNullOrWhiteSpace(message)
                        ? "阿里云百炼返回未知错误。"
                        : $"阿里云百炼请求失败：{message}");
                sessionUpdated.TrySetException(exception);
                StatusChanged?.Invoke(this, exception.Message);
                break;
        }
    }

    private void PublishSubtitle(bool isFinal)
    {
        // 原文和译文事件到达顺序不固定，因此每次发布当前可用的完整快照。
        if (string.IsNullOrWhiteSpace(_sourceText)
            && string.IsNullOrWhiteSpace(_translatedText))
        {
            return;
        }

        SubtitleUpdated?.Invoke(
            this,
            new SubtitleUpdate(
                _sourceText.Trim(),
                _translatedText.Trim(),
                isFinal,
                DateTimeOffset.Now));
    }

    private static string ReadString(JsonElement element, string propertyName)
    {
        return element.TryGetProperty(propertyName, out var value)
            ? value.GetString() ?? string.Empty
            : string.Empty;
    }

    private static async Task SendJsonAsync(
        ClientWebSocket socket,
        object payload,
        CancellationToken cancellationToken)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(payload);
        await socket.SendAsync(
            json,
            WebSocketMessageType.Text,
            endOfMessage: true,
            cancellationToken);
    }

    private static string CreateEventId()
    {
        return $"event_{Guid.NewGuid():N}";
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        _lifecycleGate.Dispose();
    }
}
