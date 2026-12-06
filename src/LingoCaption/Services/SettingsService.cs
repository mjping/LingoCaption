using System.Text.Json;
using System.IO;
using LingoCaption.Models;

namespace LingoCaption.Services;

/// <summary>在当前用户的 LocalAppData 中持久化非敏感界面偏好；语言始终使用启动默认值。</summary>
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

            // 语言不进入持久化结构；未赋值属性保留自动检测和中文的产品默认值。
            return new AppSettings
            {
                Mode = ParseMode(stored.Mode),
                InputMode = Enum.TryParse<SubtitleInputMode>(stored.InputMode, out var inputMode) && Enum.IsDefined(inputMode)
                    ? inputMode : SubtitleInputMode.Auto,
                ShowSourceText = stored.ShowSourceText,
                SubtitleFontSize = stored.SubtitleFontSize,
                VoiceActivityDetectionPreset = ParseVadPreset(stored.VadPreset),
                SummaryOutputDirectory = ParseSummaryOutputDirectory(stored.SummaryOutputDirectory)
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
            InputMode = settings.InputMode.ToString(),
            ShowSourceText = settings.ShowSourceText,
            SubtitleFontSize = settings.SubtitleFontSize,
            VadPreset = settings.VoiceActivityDetectionPreset.ToString(),
            SummaryOutputDirectory = settings.SummaryOutputDirectory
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

    private static string ParseSummaryOutputDirectory(string? value)
    {
        try
        {
            return Path.GetFullPath(
                string.IsNullOrWhiteSpace(value)
                    ? AppSettings.DefaultSummaryOutputDirectory
                    : value);
        }
        catch
        {
            return AppSettings.DefaultSummaryOutputDirectory;
        }
    }

    private sealed class StoredSettings
    {
        public string Mode { get; set; } = nameof(TranslationSessionOptions.SessionMode.Translation);
        public bool ShowSourceText { get; set; }
        public string InputMode { get; set; } = nameof(SubtitleInputMode.Auto);
        public double SubtitleFontSize { get; set; } = 34;
        public string VadPreset { get; set; } = nameof(TranslationSessionOptions.VadPreset.Balanced);
        public string? SummaryOutputDirectory { get; set; }
    }
}
