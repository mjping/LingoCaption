using LingoCaption.Audio;
using LingoCaption.Models;
using LingoCaption.Translation;

namespace LingoCaption.Services;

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
    }

    public event EventHandler<SubtitleUpdate>? SubtitleUpdated;
    public event EventHandler<string>? StatusChanged;

    public bool IsRunning { get; private set; }

    public async Task StartAsync(
        TranslationSessionOptions options,
        CancellationToken cancellationToken = default)
    {
        if (IsRunning)
        {
            return;
        }

        StatusChanged?.Invoke(this, "正在连接翻译服务…");
        await _translation.StartAsync(options, cancellationToken);

        try
        {
            await _capture.StartAsync(cancellationToken);
            IsRunning = true;
            StatusChanged?.Invoke(this, "正在监听并翻译");
        }
        catch
        {
            await _translation.StopAsync();
            throw;
        }
    }

    public async Task StopAsync()
    {
        IsRunning = false;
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

    public async ValueTask DisposeAsync()
    {
        _capture.AudioAvailable -= OnAudioAvailable;
        _capture.StatusChanged -= ForwardStatus;
        _translation.StatusChanged -= ForwardStatus;
        _translation.SubtitleUpdated -= ForwardSubtitle;
        await StopAsync();
        await _capture.DisposeAsync();
        await _translation.DisposeAsync();
    }
}
