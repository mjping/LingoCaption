using LingoCaption.Models;

namespace LingoCaption.Translation;

public interface ISpeechTranslationService : IAsyncDisposable
{
    event EventHandler<SubtitleUpdate>? SubtitleUpdated;
    event EventHandler<string>? StatusChanged;

    bool IsRunning { get; }
    Task StartAsync(TranslationSessionOptions options, CancellationToken cancellationToken = default);
    void PushAudio(byte[] pcm16Audio);
    Task StopAsync();
}
