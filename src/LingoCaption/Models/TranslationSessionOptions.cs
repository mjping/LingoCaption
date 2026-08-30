namespace LingoCaption.Models;

/// <summary>单次实时字幕会话使用的模式、语言和输出选项。</summary>
public sealed record TranslationSessionOptions
{
    public const string AutoDetectSourceLanguageCode = "auto";
    public const string ContinuousAutoDetectSourceLanguageCode = "auto-continuous";

    public enum SessionMode
    {
        Translation,
        Caption
    }

    public enum VadPreset
    {
        Fast,
        Balanced,
        Accurate
    }

    public TranslationSessionOptions(
        SessionMode mode,
        string sourceLanguage,
        string? targetLanguage,
        bool requestSourceText,
        VadPreset vadPreset = VadPreset.Balanced)
    {
        Mode = mode;
        SourceLanguage = sourceLanguage;
        TargetLanguage = targetLanguage;
        RequestSourceText = requestSourceText;
        VoiceActivityDetectionPreset = vadPreset;
    }

    public SessionMode Mode { get; }
    public string SourceLanguage { get; }
    public string? TargetLanguage { get; }
    public bool RequestSourceText { get; }
    public VadPreset VoiceActivityDetectionPreset { get; }

    public bool ShouldLockDetectedSourceLanguage => string.Equals(
        SourceLanguage,
        AutoDetectSourceLanguageCode,
        StringComparison.OrdinalIgnoreCase);

    public bool UsesAutomaticSourceLanguage =>
        ShouldLockDetectedSourceLanguage
        || string.Equals(
            SourceLanguage,
            ContinuousAutoDetectSourceLanguageCode,
            StringComparison.OrdinalIgnoreCase);
}
