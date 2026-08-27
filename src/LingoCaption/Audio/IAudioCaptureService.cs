namespace LingoCaption.Audio;

public interface IAudioCaptureService : IAsyncDisposable
{
    event EventHandler<AudioFrameEventArgs>? AudioAvailable;
    event EventHandler<string>? StatusChanged;

    bool IsRunning { get; }
    Task StartAsync(CancellationToken cancellationToken = default);
    Task StopAsync();
}
