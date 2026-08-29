namespace LingoCaption.Models;

/// <summary>可由用户调整并持久化的非敏感应用偏好。</summary>
public sealed class AppSettings
{
    public string SourceLanguage { get; set; } = TranslationSessionOptions.AutoDetectSourceLanguageCode;
    public string TargetLanguage { get; set; } = "zh";
    public bool ShowSourceText { get; set; } = true;
    public double SubtitleFontSize { get; set; } = 34;
}
