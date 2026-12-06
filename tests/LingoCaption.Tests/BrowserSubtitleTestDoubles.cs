using LingoCaption.Audio;
using LingoCaption.Browser;
using LingoCaption.BrowserProtocol;
using LingoCaption.Models;
using LingoCaption.Translation;

namespace LingoCaption.Tests;

internal sealed class BrowserTestClock : TimeProvider
{
    private long _ticks;
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() => Interlocked.Read(ref _ticks);
    public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddTicks(GetTimestamp());
    public void Advance(double seconds) => Interlocked.Add(ref _ticks, TimeSpan.FromSeconds(seconds).Ticks);
}

internal sealed class TestBrowserSource : IBrowserSubtitleSource
{
    public BrowserSnapshot? Latest { get; set; }
    public bool IsConnected { get; set; } = true;
    public string Diagnostic => "测试浏览器";
    public int Starts { get; private set; }
    public bool Stopped { get; private set; }
    public bool Disposed { get; private set; }
    public Exception? StopError { get; set; }
    public Task StartAsync(string sourceLanguage, string targetLanguage, CancellationToken cancellationToken)
    { Starts++; Stopped = false; return Task.CompletedTask; }
    public Task StopAsync() { Stopped = true; return StopError is null ? Task.CompletedTask : Task.FromException(StopError); }
    public ValueTask DisposeAsync() { Disposed = true; return ValueTask.CompletedTask; }
    public static BrowserSnapshot Snapshot(double position = 0, params BrowserCue[] cues) => new(
        1, "media", "测试视频", "en", "English", "en", "文本轨", 0, 1, position, 1, false, false, true, false, false, cues);
}

internal sealed class TestTextTranslator : ITextTranslationService
{
    public List<string> Calls { get; } = [];
    public int RequestCount => Calls.Count;
    public bool Disposed { get; private set; }
    public Func<string, CancellationToken, Task<string>> Handler { get; set; } = (text, _) => Task.FromResult("译：" + text);
    public Task<string> TranslateAsync(string text, string sourceLanguage, string targetLanguage, CancellationToken cancellationToken)
    { Calls.Add(text); return Handler(text, cancellationToken); }
    public ValueTask DisposeAsync() { Disposed = true; return ValueTask.CompletedTask; }
}

internal sealed class TestBrowserAudioCapture : IAudioCaptureService
{
    public event EventHandler<AudioFrameEventArgs>? AudioAvailable { add { } remove { } }
    public event EventHandler<string>? StatusChanged { add { } remove { } }
    public bool IsRunning { get; private set; }
    public int Starts { get; private set; }
    public Task StartAsync(CancellationToken cancellationToken = default) { Starts++; IsRunning = true; return Task.CompletedTask; }
    public Task StopAsync() { IsRunning = false; return Task.CompletedTask; }
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

internal sealed class TestBrowserSpeechService : ISpeechTranslationService
{
    public event EventHandler<SubtitleUpdate>? SubtitleUpdated;
    public event EventHandler<string>? StatusChanged { add { } remove { } }
    public event EventHandler<TranslationSessionStatistics>? StatisticsUpdated { add { } remove { } }
    public event EventHandler<TranslationSessionInterruptedEventArgs>? SessionInterrupted { add { } remove { } }
    public bool IsRunning { get; private set; }
    public int Starts { get; private set; }
    public long SubmittedBytes { get; private set; }
    public Task StartAsync(TranslationSessionOptions options, CancellationToken cancellationToken = default)
    { Starts++; IsRunning = true; return Task.CompletedTask; }
    public Task StopAsync() { IsRunning = false; return Task.CompletedTask; }
    public void PushAudio(byte[] pcm16Audio) => SubmittedBytes += pcm16Audio.Length;
    public void Emit(SubtitleUpdate update) => SubtitleUpdated?.Invoke(this, update);
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
