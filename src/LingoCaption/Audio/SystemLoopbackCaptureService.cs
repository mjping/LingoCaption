using NAudio.Wave;

namespace LingoCaption.Audio;

public sealed class SystemLoopbackCaptureService : IAudioCaptureService
{
    private readonly object _sync = new();
    private WasapiRecorder? _recorder;

    public event EventHandler<AudioFrameEventArgs>? AudioAvailable;
    public event EventHandler<string>? StatusChanged;

    public bool IsRunning { get; private set; }

    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_sync)
        {
            if (IsRunning)
            {
                return Task.CompletedTask;
            }

            _recorder = new WasapiRecorderBuilder()
                .WithLoopbackCapture()
                .WithFormat(new WaveFormat(16_000, 16, 1))
                .Build();

            _recorder.DataAvailable += (buffer, _, _, qpcPosition) =>
            {
                if (!IsRunning || buffer.IsEmpty)
                {
                    return;
                }

                AudioAvailable?.Invoke(
                    this,
                    new AudioFrameEventArgs(buffer.ToArray(), qpcPosition));
            };

            _recorder.RecordingStopped += (_, args) =>
            {
                IsRunning = false;
                if (args.Exception is not null)
                {
                    StatusChanged?.Invoke(this, $"音频捕获停止：{args.Exception.Message}");
                }
            };

            _recorder.StartRecording();
            IsRunning = true;
        }

        StatusChanged?.Invoke(this, "正在监听系统声音");
        return Task.CompletedTask;
    }

    public Task StopAsync()
    {
        WasapiRecorder? recorder;
        lock (_sync)
        {
            recorder = _recorder;
            _recorder = null;
            IsRunning = false;
        }

        if (recorder is not null)
        {
            recorder.StopRecording();
            recorder.Dispose();
        }

        StatusChanged?.Invoke(this, "系统声音监听已停止");
        return Task.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
    }
}
