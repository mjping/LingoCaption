using System.Text.Json;
using System.IO;
using LingoCaption.Models;

namespace LingoCaption.Services;

public sealed class SettingsService
{
    private readonly string _settingsPath;
    private readonly JsonSerializerOptions _jsonOptions = new() { WriteIndented = true };

    public SettingsService(string? settingsPath = null)
    {
        _settingsPath = settingsPath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "LingoCaption",
            "settings.json");
    }

    public AppSettings Load()
    {
        try
        {
            if (!File.Exists(_settingsPath))
            {
                return new AppSettings();
            }

            var stored = JsonSerializer.Deserialize<StoredSettings>(
                File.ReadAllText(_settingsPath),
                _jsonOptions);

            if (stored is null)
            {
                return new AppSettings();
            }

            return new AppSettings
            {
                SourceLanguage = stored.SourceLanguage,
                TargetLanguage = stored.TargetLanguage,
                ShowSourceText = stored.ShowSourceText,
                SubtitleFontSize = stored.SubtitleFontSize
            };
        }
        catch
        {
            return new AppSettings();
        }
    }

    public void Save(AppSettings settings)
    {
        var directory = Path.GetDirectoryName(_settingsPath)
            ?? throw new InvalidOperationException("无法确定设置文件目录。");
        Directory.CreateDirectory(directory);

        var stored = new StoredSettings
        {
            SourceLanguage = settings.SourceLanguage,
            TargetLanguage = settings.TargetLanguage,
            ShowSourceText = settings.ShowSourceText,
            SubtitleFontSize = settings.SubtitleFontSize
        };

        File.WriteAllText(_settingsPath, JsonSerializer.Serialize(stored, _jsonOptions));
    }

    private sealed class StoredSettings
    {
        public string SourceLanguage { get; set; } = "en";
        public string TargetLanguage { get; set; } = "zh";
        public bool ShowSourceText { get; set; } = true;
        public double SubtitleFontSize { get; set; } = 34;
    }
}
