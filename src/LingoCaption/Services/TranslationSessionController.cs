using LingoCaption.Audio;
using LingoCaption.Models;
using LingoCaption.Translation;

namespace LingoCaption.Services;

/// <summary>
/// 协调音频捕获与实时字幕的生命周期，并将两个后端的事件统一转发给 UI。
/// </summary>
public sealed class TranslationSessionController : IAsyncDisposable
{
    private readonly IAudioCaptureService _capture;
    private readonly ISpeechTranslationService _translation;

    public TranslationSessionController(
        IAudioCaptureService capture,
        ISpeechTranslationService translation)
    {
        _capture = capture;
        _translation = translation;
        _capture.AudioAvailable += OnAudioAvailable;
        _capture.StatusChanged += ForwardStatus;
        _translation.StatusChanged += ForwardStatus;
        _translation.SubtitleUpdated += ForwardSubtitle;
        _translation.StatisticsUpdated += ForwardStatistics;
    }

    public event EventHandler<SubtitleUpdate>? SubtitleUpdated;
    public event EventHandler<string>? StatusChanged;
    public event EventHandler<TranslationSessionStatistics>? StatisticsUpdated;

    public bool IsRunning { get; private set; }

    public async Task StartAsync(
        TranslationSessionOptions options,
        CancellationToken cancellationToken = default)
    {
        if (IsRunning)
        {
            return;
        }

        // 先建立云端连接，再启动捕获，避免会话尚未就绪时丢失开头音频。
        StatusChanged?.Invoke(this, "正在连接字幕服务…");
        await _translation.StartAsync(options, cancellationToken);

        try
        {
            await _capture.StartAsync(cancellationToken);
            IsRunning = true;
            StatusChanged?.Invoke(this, "正在监听系统声音");
        }
        catch
        {
            // 捕获启动失败时回滚已经建立的远端会话，保持生命周期对称。
            await _translation.StopAsync();
            throw;
        }
    }

    public async Task StopAsync()
    {
        IsRunning = false;
        // 先阻止新音频进入，再让字幕服务发送结束事件并释放连接。
        await _capture.StopAsync();
        await _translation.StopAsync();
        StatusChanged?.Invoke(this, "已停止");
    }

    private void OnAudioAvailable(object? sender, AudioFrameEventArgs e)
    {
        _translation.PushAudio(e.Data);
    }

    private void ForwardStatus(object? sender, string status)
    {
        StatusChanged?.Invoke(this, status);
    }

    private void ForwardSubtitle(object? sender, SubtitleUpdate update)
    {
        SubtitleUpdated?.Invoke(this, update);
    }

    private void ForwardStatistics(object? sender, TranslationSessionStatistics statistics)
    {
        StatisticsUpdated?.Invoke(this, statistics);
    }

    public async ValueTask DisposeAsync()
    {
        // 先解除事件，确保关闭期间的尾部回调不会再传递给已销毁的 UI。
        _capture.AudioAvailable -= OnAudioAvailable;
        _capture.StatusChanged -= ForwardStatus;
        _translation.StatusChanged -= ForwardStatus;
        _translation.SubtitleUpdated -= ForwardSubtitle;
        _translation.StatisticsUpdated -= ForwardStatistics;
        await StopAsync();
        await _capture.DisposeAsync();
        await _translation.DisposeAsync();
    }
}
