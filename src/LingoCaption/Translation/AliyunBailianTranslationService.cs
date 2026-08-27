using System.Buffers;
using System.IO;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading.Channels;
using LingoCaption.Models;

namespace LingoCaption.Translation;

public sealed class AliyunBailianTranslationService : ISpeechTranslationService
{
    private const int AudioQueueCapacity = 128;
    private static readonly TimeSpan ConnectionTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan ShutdownTimeout = TimeSpan.FromSeconds(8);

    private readonly object _stateSync = new();
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private readonly AliyunBailianOptions _providerOptions;

    private ClientWebSocket? _socket;
    private Channel<byte[]>? _audioChannel;
    private CancellationTokenSource? _sessionCancellation;
    private Task? _sendTask;
    private Task? _receiveTask;
    private TaskCompletionSource<bool>? _sessionFinished;
    private bool _isRunning;
    private int _audioBacklogReported;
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
            var sessionUpdated = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var sessionFinished = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var audioChannel = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(AudioQueueCapacity)
            {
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
            using var startCancellation = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken,
                sessionCancellation.Token,
                connectionTimeout.Token);

            try
            {
                await socket.ConnectAsync(
                    _providerOptions.CreateRealtimeEndpoint(),
                    startCancellation.Token);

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
            // A remote session can close before the graceful shutdown completes.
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
                    // Expected when a session is canceled or the remote endpoint closes first.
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
                    // Disposal below still releases the socket.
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
        return new
        {
            event_id = CreateEventId(),
            type = "session.update",
            session = new
            {
                modalities = new[] { "text" },
                sample_rate = 16_000,
                input_audio_format = "pcm",
                input_audio_transcription = new
                {
                    model = "qwen3-asr-flash-realtime",
                    language = options.SourceLanguage
                },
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
                _sourceText = string.Empty;
                _translatedText = string.Empty;
                _translationIsFinal = false;
                break;

            case "conversation.item.input_audio_transcription.text":
                _sourceText = ReadString(root, "text") + ReadString(root, "stash");
                PublishSubtitle(_translationIsFinal);
                break;

            case "conversation.item.input_audio_transcription.completed":
                _sourceText = ReadString(root, "transcript");
                PublishSubtitle(_translationIsFinal);
                break;

            case "response.text.text":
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
