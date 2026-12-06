using LingoCaption.BrowserProtocol;

namespace LingoCaption.Browser;

public interface IBrowserSubtitleSource : IAsyncDisposable
{
    BrowserSnapshot? Latest { get; }
    bool IsConnected { get; }
    string Diagnostic { get; }
    Task StartAsync(string sourceLanguage, string targetLanguage, CancellationToken cancellationToken);
    Task StopAsync();
}
