namespace LingoCaption.Models;

/// <summary>单次实时翻译会话使用的源语言和目标语言。</summary>
public sealed record TranslationSessionOptions(
    string SourceLanguage,
    string TargetLanguage)
{
    public const string AutoDetectSourceLanguageCode = "auto";
}
