namespace LingoCaption.Audio;

/// <summary>
/// 定义连续音频捕获后端。实现可以替换，但输出格式必须与翻译服务约定保持一致。
/// </summary>
public interface IAudioCaptureService : IAsyncDisposable
{
    /// <summary>在捕获线程上发布一帧 PCM 音频。</summary>
    event EventHandler<AudioFrameEventArgs>? AudioAvailable;

    /// <summary>发布可展示给用户的捕获状态。</summary>
    event EventHandler<string>? StatusChanged;

    bool IsRunning { get; }

    /// <summary>启动连续捕获；重复调用不会创建第二个捕获器。</summary>
    Task StartAsync(CancellationToken cancellationToken = default);

    /// <summary>停止捕获并释放当前设备资源。</summary>
    Task StopAsync();
}
