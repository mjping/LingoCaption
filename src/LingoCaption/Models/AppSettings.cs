namespace LingoCaption.Models;

public sealed class AppSettings
{
    public string SourceLanguage { get; set; } = "en";
    public string TargetLanguage { get; set; } = "zh";
    public bool ShowSourceText { get; set; } = true;
    public double SubtitleFontSize { get; set; } = 34;
}
