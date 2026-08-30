using System.Collections.Concurrent;
using LingoCaption.Audio;
using LingoCaption.Models;
using LingoCaption.Services;
using LingoCaption.Translation;

namespace LingoCaption.Tests;

public sealed class TranslationSessionControllerTests
{
    [Fact]
    public async Task Interruption_RetriesUntilCurrentSessionIsRestored()
    {
        var capture = new FakeAudioCaptureService();
        var translation = new FakeSpeechTranslationService();
        await using var controller = new TranslationSessionController(
            capture,
            translation,
            maximumReconnectAttempts: 3,
            reconnectDelayProvider: _ => TimeSpan.Zero);
        var states = new ConcurrentQueue<TranslationSessionStateChangedEventArgs>();
        var reconnected = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        controller.SessionStateChanged += (_, state) =>
        {
            states.Enqueue(state);
            if (translation.StartCount >= 3 && state.IsRunning && !state.IsReconnecting)
            {
                reconnected.TrySetResult(true);
            }
        };

        await controller.StartAsync(CreateOptions());
        translation.StartFailuresRemaining = 1;
        translation.Interrupt("测试连接中断");

        await reconnected.Task.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.True(controller.IsRunning);
        Assert.Equal(3, translation.StartCount);
        Assert.Equal(2, capture.StartCount);
        Assert.Contains(states, state => state.IsReconnecting);
        Assert.Contains(states, state => state.IsRunning && !state.IsReconnecting);
    }

    [Fact]
    public async Task ExhaustedRetries_StopsSessionAndAllowsARegularRestart()
    {
        var capture = new FakeAudioCaptureService();
        var translation = new FakeSpeechTranslationService();
        await using var controller = new TranslationSessionController(
            capture,
            translation,
            maximumReconnectAttempts: 2,
            reconnectDelayProvider: _ => TimeSpan.Zero);
        var stopped = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        controller.SessionStateChanged += (_, state) =>
        {
            if (!state.IsRunning)
            {
                stopped.TrySetResult(true);
            }
        };

        await controller.StartAsync(CreateOptions());
        translation.AlwaysFailStart = true;
        translation.Interrupt("测试连接中断");
        await stopped.Task.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.False(controller.IsRunning);
        Assert.Equal(3, translation.StartCount);
        Assert.False(capture.IsRunning);

        translation.AlwaysFailStart = false;
        await controller.StartAsync(CreateOptions());
        Assert.True(controller.IsRunning);
        Assert.Equal(4, translation.StartCount);
    }

    [Fact]
    public async Task StopDuringBackoff_CancelsReconnectBeforeCreatingAnotherSession()
    {
        var capture = new FakeAudioCaptureService();
        var translation = new FakeSpeechTranslationService();
        await using var controller = new TranslationSessionController(
            capture,
            translation,
            maximumReconnectAttempts: 3,
            reconnectDelayProvider: _ => TimeSpan.FromMinutes(1));
        var reconnecting = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        controller.SessionStateChanged += (_, state) =>
        {
            if (state.IsReconnecting)
            {
                reconnecting.TrySetResult(true);
            }
        };

        await controller.StartAsync(CreateOptions());
        translation.Interrupt("测试连接中断");
        await reconnecting.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await controller.StopAsync().WaitAsync(TimeSpan.FromSeconds(2));

        Assert.False(controller.IsRunning);
        Assert.Equal(1, translation.StartCount);
        Assert.False(capture.IsRunning);
    }

    private static TranslationSessionOptions CreateOptions()
    {
        return new TranslationSessionOptions(
            TranslationSessionOptions.SessionMode.Caption,
            sourceLanguage: "zh",
            targetLanguage: null,
            requestSourceText: false);
    }

    private sealed class FakeAudioCaptureService : IAudioCaptureService
    {
        public event EventHandler<AudioFrameEventArgs>? AudioAvailable
        {
            add { }
            remove { }
        }

        public event EventHandler<string>? StatusChanged
        {
            add { }
            remove { }
        }

        public bool IsRunning { get; private set; }
        public int StartCount { get; private set; }
        public int StopCount { get; private set; }

        public Task StartAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            StartCount++;
            IsRunning = true;
            return Task.CompletedTask;
        }

        public Task StopAsync()
        {
            StopCount++;
            IsRunning = false;
            return Task.CompletedTask;
        }

        public async ValueTask DisposeAsync()
        {
            await StopAsync();
        }
    }

    private sealed class FakeSpeechTranslationService : ISpeechTranslationService
    {
        private EventHandler<TranslationSessionInterruptedEventArgs>? _sessionInterrupted;

        public event EventHandler<SubtitleUpdate>? SubtitleUpdated
        {
            add { }
            remove { }
        }

        public event EventHandler<string>? StatusChanged
        {
            add { }
            remove { }
        }

        public event EventHandler<TranslationSessionStatistics>? StatisticsUpdated
        {
            add { }
            remove { }
        }

        public event EventHandler<TranslationSessionInterruptedEventArgs>? SessionInterrupted
        {
            add => _sessionInterrupted += value;
            remove => _sessionInterrupted -= value;
        }

        public bool IsRunning { get; private set; }
        public int StartCount { get; private set; }
        public int StopCount { get; private set; }
        public int StartFailuresRemaining { get; set; }
        public bool AlwaysFailStart { get; set; }

        public Task StartAsync(
            TranslationSessionOptions options,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            StartCount++;
            if (AlwaysFailStart || StartFailuresRemaining > 0)
            {
                StartFailuresRemaining = Math.Max(0, StartFailuresRemaining - 1);
                IsRunning = false;
                throw new InvalidOperationException("模拟重连失败");
            }

            IsRunning = true;
            return Task.CompletedTask;
        }

        public void PushAudio(byte[] pcm16Audio)
        {
        }

        public Task StopAsync()
        {
            StopCount++;
            IsRunning = false;
            return Task.CompletedTask;
        }

        public void Interrupt(string message)
        {
            IsRunning = false;
            _sessionInterrupted?.Invoke(
                this,
                new TranslationSessionInterruptedEventArgs(message));
        }

        public async ValueTask DisposeAsync()
        {
            await StopAsync();
        }
    }
}
