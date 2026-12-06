namespace LingoCaption.Translation;

public interface ITextTranslationService : IAsyncDisposable
{
    int RequestCount { get; }
    Task<string> TranslateAsync(string text, string sourceLanguage, string targetLanguage, CancellationToken cancellationToken);
}
