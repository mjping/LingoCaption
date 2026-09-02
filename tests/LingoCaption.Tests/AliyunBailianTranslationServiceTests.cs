using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using LingoCaption.Models;
using LingoCaption.Translation;

namespace LingoCaption.Tests;

public sealed class AliyunBailianTranslationServiceTests
{
    [Fact]
    public async Task TranslationProtocol_CorrelatesStreamingEventsAndCompletesSegment()
    {
        var connection = new FakeRealtimeWebSocketConnection();
        var factory = new FakeRealtimeWebSocketConnectionFactory(connection);
        await using var service = new AliyunBailianTranslationService(
            CreateProviderOptions(),
            factory);
        var finalSubtitle = new TaskCompletionSource<SubtitleUpdate>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var completedStatistics = new TaskCompletionSource<TranslationSessionStatistics>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        service.SubtitleUpdated += (_, update) =>
        {
            if (update.IsFinal)
            {
                finalSubtitle.TrySetResult(update);
            }
        };
        service.StatisticsUpdated += (_, statistics) =>
        {
            if (statistics.CompletedSegmentCount == 1)
            {
                completedStatistics.TrySetResult(statistics);
            }
        };

        await service.StartAsync(new TranslationSessionOptions(
            TranslationSessionOptions.SessionMode.Translation,
            sourceLanguage: "en",
            targetLanguage: "zh",
            requestSourceText: false));

        connection.EnqueueJson("""
            {"type":"input_audio_buffer.speech_started","item_id":"input-1"}
            """);
        connection.EnqueueJson("""
            {"type":"conversation.item.created","item":{"id":"input-1","role":"user"}}
            """);
        connection.EnqueueJson("""
            {"type":"conversation.item.created","previous_item_id":"input-1","item":{"id":"output-1","role":"assistant"}}
            """);
        connection.EnqueueJson("""
            {"type":"response.text.text","item_id":"output-1","response_id":"response-1","text":"你","stash":"好"}
            """);
        connection.EnqueueJson("""
            {"type":"response.text.done","item_id":"output-1","response_id":"response-1","text":"你好"}
            """);
        connection.EnqueueJson("""
            {"type":"response.done","response":{"id":"response-1","status":"completed","output":[{"id":"output-1"}]}}
            """);

        var subtitle = await finalSubtitle.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var statistics = await completedStatistics.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal("你好", subtitle.PrimaryText);
        Assert.Equal("input-1", subtitle.SegmentId);
        Assert.Equal(1, statistics.DetectedSegmentCount);
        Assert.Equal(1, statistics.CompletedSegmentCount);

        service.PushAudio([1, 0, 2, 0]);
        await WaitUntilAsync(
            () => connection.SentEventTypes.Contains("input_audio_buffer.append"),
            TimeSpan.FromSeconds(2));

        using var sessionUpdate = JsonDocument.Parse(
            connection.SentMessages.First(message => ReadEventType(message) == "session.update"));
        Assert.Equal(
            16_000,
            sessionUpdate.RootElement.GetProperty("session").GetProperty("sample_rate").GetInt32());
        Assert.Equal(
            JsonValueKind.Null,
            sessionUpdate.RootElement
                .GetProperty("session")
                .GetProperty("input_audio_transcription")
                .GetProperty("model")
                .ValueKind);

        await service.StopAsync();
        Assert.Contains("session.finish", connection.SentEventTypes);
    }

    [Fact]
    public async Task SpeechStopped_PublishesLatestSegmentSnapshot()
    {
        var connection = new FakeRealtimeWebSocketConnection();
        await using var service = new AliyunBailianTranslationService(
            CreateProviderOptions(),
            new FakeRealtimeWebSocketConnectionFactory(connection));
        var speechStoppedSubtitle = new TaskCompletionSource<SubtitleUpdate>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        service.SubtitleUpdated += (_, update) =>
        {
            if (update.SpeechStopped)
            {
                speechStoppedSubtitle.TrySetResult(update);
            }
        };

        await service.StartAsync(new TranslationSessionOptions(
            TranslationSessionOptions.SessionMode.Caption,
            sourceLanguage: "zh",
            targetLanguage: null,
            requestSourceText: false));

        connection.EnqueueJson("""
            {"type":"input_audio_buffer.speech_started","item_id":"input-1"}
            """);
        connection.EnqueueJson("""
            {"type":"conversation.item.input_audio_transcription.text","item_id":"input-1","text":"你","stash":"好"}
            """);
        connection.EnqueueJson("""
            {"type":"input_audio_buffer.speech_stopped","item_id":"input-1"}
            """);

        var subtitle = await speechStoppedSubtitle.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal("你好", subtitle.PrimaryText);
        Assert.True(subtitle.SpeechStopped);
        Assert.False(subtitle.IsFinal);

        await service.StopAsync();
    }

    [Fact]
    public async Task UnexpectedClose_RaisesStructuredInterruptionAndStopsProviderState()
    {
        var connection = new FakeRealtimeWebSocketConnection();
        await using var service = new AliyunBailianTranslationService(
            CreateProviderOptions(),
            new FakeRealtimeWebSocketConnectionFactory(connection));
        var interruption = new TaskCompletionSource<TranslationSessionInterruptedEventArgs>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        service.SessionInterrupted += (_, args) => interruption.TrySetResult(args);

        await service.StartAsync(new TranslationSessionOptions(
            TranslationSessionOptions.SessionMode.Caption,
            sourceLanguage: "zh",
            targetLanguage: null,
            requestSourceText: false));

        connection.EnqueueClose();
        var args = await interruption.Task.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Contains("远端关闭", args.Message, StringComparison.Ordinal);
        Assert.False(service.IsRunning);
        await service.StopAsync();
    }

    [Fact]
    public async Task StartAsync_CapacityCloseReportsProviderReasonWithoutWaitingForTimeout()
    {
        var connection = new FakeRealtimeWebSocketConnection
        {
            SessionUpdateCloseStatus = WebSocketCloseStatus.InternalServerError,
            SessionUpdateCloseDescription =
                "Too many requests. Your requests are being throttled due to system capacity limits. Please try again later."
        };
        await using var service = new AliyunBailianTranslationService(
            CreateProviderOptions(),
            new FakeRealtimeWebSocketConnectionFactory(connection));
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(2));

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.StartAsync(
                new TranslationSessionOptions(
                    TranslationSessionOptions.SessionMode.Caption,
                    sourceLanguage: "zh",
                    targetLanguage: null,
                    requestSourceText: false),
                cancellation.Token));

        Assert.Contains("服务容量暂时不足", exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("连接阿里云百炼超时", exception.Message, StringComparison.Ordinal);
        Assert.False(service.IsRunning);
    }

    [Fact]
    public async Task SegmentSequence_RemainsMonotonicAcrossRestart()
    {
        var firstConnection = new FakeRealtimeWebSocketConnection();
        var secondConnection = new FakeRealtimeWebSocketConnection();
        await using var service = new AliyunBailianTranslationService(
            CreateProviderOptions(),
            new FakeRealtimeWebSocketConnectionFactory(firstConnection, secondConnection));
        var subtitles = Channel.CreateUnbounded<SubtitleUpdate>();
        service.SubtitleUpdated += (_, update) =>
        {
            if (update.IsFinal)
            {
                subtitles.Writer.TryWrite(update);
            }
        };
        var options = new TranslationSessionOptions(
            TranslationSessionOptions.SessionMode.Caption,
            sourceLanguage: "zh",
            targetLanguage: null,
            requestSourceText: false);

        await service.StartAsync(options);
        firstConnection.EnqueueJson("""
            {"type":"conversation.item.input_audio_transcription.completed","item_id":"input-1","transcript":"第一句"}
            """);
        var firstSubtitle = await subtitles.Reader.ReadAsync().AsTask()
            .WaitAsync(TimeSpan.FromSeconds(2));
        await service.StopAsync();

        await service.StartAsync(options);
        secondConnection.EnqueueJson("""
            {"type":"conversation.item.input_audio_transcription.completed","item_id":"input-2","transcript":"第二句"}
            """);
        var secondSubtitle = await subtitles.Reader.ReadAsync().AsTask()
            .WaitAsync(TimeSpan.FromSeconds(2));

        Assert.True(secondSubtitle.SegmentSequence > firstSubtitle.SegmentSequence);
        await service.StopAsync();
    }

    private static AliyunBailianOptions CreateProviderOptions()
    {
        return new AliyunBailianOptions
        {
            ApiKey = "test-key",
            WorkspaceId = "test-workspace",
            Region = "cn-beijing",
            Model = "test-translation-model"
        };
    }

    private static string ReadEventType(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.GetProperty("type").GetString() ?? string.Empty;
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        using var cancellation = new CancellationTokenSource(timeout);
        while (!condition())
        {
            await Task.Delay(10, cancellation.Token);
        }
    }

    private sealed class FakeRealtimeWebSocketConnectionFactory(
        params FakeRealtimeWebSocketConnection[] connections) : IRealtimeWebSocketConnectionFactory
    {
        private readonly ConcurrentQueue<FakeRealtimeWebSocketConnection> _connections =
            new(connections);

        public IRealtimeWebSocketConnection Create(
            string apiKey,
            TimeSpan keepAliveInterval,
            TimeSpan keepAliveTimeout)
        {
            return _connections.TryDequeue(out var connection)
                ? connection
                : throw new InvalidOperationException("没有可用的测试 WebSocket 连接。");
        }
    }

    private sealed class FakeRealtimeWebSocketConnection : IRealtimeWebSocketConnection
    {
        private readonly object _stateSync = new();
        private readonly Channel<RealtimeWebSocketMessage> _incoming =
            Channel.CreateUnbounded<RealtimeWebSocketMessage>();
        private readonly ConcurrentQueue<string> _sentMessages = new();
        private WebSocketState _state = WebSocketState.None;

        public WebSocketCloseStatus? SessionUpdateCloseStatus { get; init; }
        public string? SessionUpdateCloseDescription { get; init; }

        public WebSocketState State
        {
            get
            {
                lock (_stateSync)
                {
                    return _state;
                }
            }
        }

        public IReadOnlyList<string> SentMessages => _sentMessages.ToArray();

        public IReadOnlyList<string> SentEventTypes =>
            _sentMessages.Select(ReadEventType).ToArray();

        public Task ConnectAsync(Uri endpoint, CancellationToken cancellationToken)
        {
            SetState(WebSocketState.Open);
            return Task.CompletedTask;
        }

        public ValueTask SendTextAsync(
            ReadOnlyMemory<byte> payload,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var json = Encoding.UTF8.GetString(payload.Span);
            _sentMessages.Enqueue(json);
            switch (ReadEventType(json))
            {
                case "session.update":
                    if (SessionUpdateCloseStatus is WebSocketCloseStatus closeStatus)
                    {
                        EnqueueClose(closeStatus, SessionUpdateCloseDescription);
                    }
                    else
                    {
                        EnqueueJson("{\"type\":\"session.updated\"}");
                    }
                    break;

                case "session.finish":
                    EnqueueJson("{\"type\":\"session.finished\"}");
                    break;
            }

            return ValueTask.CompletedTask;
        }

        public Task<RealtimeWebSocketMessage> ReceiveAsync(CancellationToken cancellationToken)
        {
            return _incoming.Reader.ReadAsync(cancellationToken).AsTask();
        }

        public Task CloseOutputAsync(
            WebSocketCloseStatus closeStatus,
            string statusDescription,
            CancellationToken cancellationToken)
        {
            SetState(WebSocketState.CloseSent);
            return Task.CompletedTask;
        }

        public void Abort()
        {
            SetState(WebSocketState.Aborted);
            _incoming.Writer.TryComplete();
        }

        public void Dispose()
        {
            SetState(WebSocketState.Closed);
            _incoming.Writer.TryComplete();
        }

        public void EnqueueJson(string json)
        {
            _incoming.Writer.TryWrite(new RealtimeWebSocketMessage(
                WebSocketMessageType.Text,
                Encoding.UTF8.GetBytes(json)));
        }

        public void EnqueueClose(
            WebSocketCloseStatus? closeStatus = null,
            string? closeStatusDescription = null)
        {
            SetState(WebSocketState.CloseReceived);
            _incoming.Writer.TryWrite(new RealtimeWebSocketMessage(
                WebSocketMessageType.Close,
                ReadOnlyMemory<byte>.Empty,
                closeStatus,
                closeStatusDescription));
        }

        private void SetState(WebSocketState state)
        {
            lock (_stateSync)
            {
                _state = state;
            }
        }
    }
}
