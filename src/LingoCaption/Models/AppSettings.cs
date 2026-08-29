namespace LingoCaption.Models;

/// <summary>可由用户调整并持久化的非敏感应用偏好。</summary>
public sealed class AppSettings
{
    public TranslationSessionOptions.SessionMode Mode { get; set; } =
        TranslationSessionOptions.SessionMode.Translation;
    public string SourceLanguage { get; set; } = TranslationSessionOptions.AutoDetectSourceLanguageCode;
    public string TargetLanguage { get; set; } = "zh";
    public bool ShowSourceText { get; set; }
    public double SubtitleFontSize { get; set; } = 34;
    public TranslationSessionOptions.VadPreset VoiceActivityDetectionPreset { get; set; } =
        TranslationSessionOptions.VadPreset.Balanced;
}
