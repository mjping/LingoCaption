using NAudio.Wave;

namespace LingoCaption.Audio;

/// <summary>通过 WASAPI 回环捕获 Windows 正在播放的系统音频。</summary>
public sealed class SystemLoopbackCaptureService : IAudioCaptureService
{
    // NAudio 回调与 UI 操作可能并发发生，捕获器状态统一由此锁保护。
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

            // 云端实时翻译接口要求 16 kHz、16-bit、单声道 PCM。
            _recorder = new WasapiRecorderBuilder()
                .WithLoopbackCapture()
                .WithFormat(new WaveFormat(16_000, 16, 1))
                .Build();

            _recorder.DataAvailable += (buffer, _, _, qpcPosition) =>
            {
                // 此回调不在 WPF UI 线程；复制数据以脱离 NAudio 缓冲区的生命周期。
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
            // 先从共享状态移除捕获器，防止并发停止重复释放同一原生资源。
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
