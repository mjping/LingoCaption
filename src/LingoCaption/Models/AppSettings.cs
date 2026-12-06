using System.IO;

namespace LingoCaption.Models;

/// <summary>可由用户调整并持久化的非敏感应用偏好。</summary>
public sealed class AppSettings
{
    public static string DefaultSummaryOutputDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
        "LingoCaption");

    public TranslationSessionOptions.SessionMode Mode { get; set; } =
        TranslationSessionOptions.SessionMode.Translation;
    public string SourceLanguage { get; set; } = TranslationSessionOptions.AutoDetectSourceLanguageCode;
    public string TargetLanguage { get; set; } = "zh";
    public bool ShowSourceText { get; set; }
    public SubtitleInputMode InputMode { get; set; } = SubtitleInputMode.Auto;
    public double SubtitleFontSize { get; set; } = 34;
    public TranslationSessionOptions.VadPreset VoiceActivityDetectionPreset { get; set; } =
        TranslationSessionOptions.VadPreset.Balanced;
    public string SummaryOutputDirectory { get; set; } = DefaultSummaryOutputDirectory;
}
