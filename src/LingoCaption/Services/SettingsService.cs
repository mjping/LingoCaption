using System.Text.Json;
using System.IO;
using LingoCaption.Models;

namespace LingoCaption.Services;

/// <summary>在当前用户的 LocalAppData 中持久化非敏感的界面与语言偏好。</summary>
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
                Mode = ParseMode(stored.Mode),
                SourceLanguage = stored.SourceLanguage,
                TargetLanguage = stored.TargetLanguage,
                ShowSourceText = stored.ShowSourceText,
                SubtitleFontSize = stored.SubtitleFontSize,
                VoiceActivityDetectionPreset = ParseVadPreset(stored.VadPreset)
            };
        }
        catch
        {
            // 偏好文件损坏不应阻止应用启动，回退到安全的产品默认值。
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
            Mode = settings.Mode.ToString(),
            SourceLanguage = settings.SourceLanguage,
            TargetLanguage = settings.TargetLanguage,
            ShowSourceText = settings.ShowSourceText,
            SubtitleFontSize = settings.SubtitleFontSize,
            VadPreset = settings.VoiceActivityDetectionPreset.ToString()
        };

        File.WriteAllText(_settingsPath, JsonSerializer.Serialize(stored, _jsonOptions));
    }

    private static TranslationSessionOptions.SessionMode ParseMode(string? value)
    {
        return Enum.TryParse(value, ignoreCase: true, out TranslationSessionOptions.SessionMode mode)
               && Enum.IsDefined(mode)
            ? mode
            : TranslationSessionOptions.SessionMode.Translation;
    }

    private static TranslationSessionOptions.VadPreset ParseVadPreset(string? value)
    {
        return Enum.TryParse(
                   value,
                   ignoreCase: true,
                   out TranslationSessionOptions.VadPreset preset)
               && Enum.IsDefined(preset)
            ? preset
            : TranslationSessionOptions.VadPreset.Balanced;
    }

    private sealed class StoredSettings
    {
        public string Mode { get; set; } = nameof(TranslationSessionOptions.SessionMode.Translation);
        public string SourceLanguage { get; set; } = "en";
        public string TargetLanguage { get; set; } = "zh";
        public bool ShowSourceText { get; set; }
        public double SubtitleFontSize { get; set; } = 34;
        public string VadPreset { get; set; } = nameof(TranslationSessionOptions.VadPreset.Balanced);
    }
}
