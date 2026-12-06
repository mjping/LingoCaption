using System.IO;
using System.Text.Json;
using LingoCaption.Models;

namespace LingoCaption.Services;

/// <summary>
/// 读取随应用发布的默认配置，并用未提交的本地配置覆盖云端连接参数。
/// </summary>
public sealed class ApplicationConfigurationService
{
    private const string BaseFileName = "appsettings.json";
    private const string LocalFileName = "appsettings.local.json";

    private readonly string _baseDirectory;
    private readonly JsonSerializerOptions _jsonOptions = new()
    {
        AllowTrailingCommas = true,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip
    };

    public ApplicationConfigurationService(string? baseDirectory = null)
    {
        _baseDirectory = baseDirectory ?? AppContext.BaseDirectory;
    }

    public AliyunBailianOptions LoadAliyunBailianOptions()
    {
        var values = LoadConfiguration();

        return new AliyunBailianOptions
        {
            ApiKey = values.ApiKey ?? string.Empty,
            WorkspaceId = values.WorkspaceId ?? string.Empty,
            Region = values.Region ?? "cn-beijing",
            Model = values.Model ?? "qwen3.5-livetranslate-flash-realtime"
        };
    }

    public AliyunVideoSummaryOptions LoadAliyunVideoSummaryOptions()
    {
        var values = LoadConfiguration();
        return new AliyunVideoSummaryOptions
        {
            ApiKey = values.ApiKey ?? string.Empty,
            WorkspaceId = values.WorkspaceId ?? string.Empty,
            Region = values.Region ?? "cn-beijing",
            TranscriptionModel = values.TranscriptionModel ?? "qwen3-asr-flash-filetrans",
            SummaryModel = values.SummaryModel ?? "qwen3.7-flash"
        };
    }

    public AliyunTextTranslationOptions LoadAliyunTextTranslationOptions()
    {
        var values = LoadConfiguration();
        return new AliyunTextTranslationOptions
        {
            ApiKey = values.ApiKey ?? string.Empty,
            WorkspaceId = values.WorkspaceId ?? string.Empty,
            Region = values.Region ?? "cn-beijing",
            Model = values.TextTranslationModel ?? "qwen-mt-flash"
        };
    }

    private MutableAliyunBailianOptions LoadConfiguration()
    {
        var values = new MutableAliyunBailianOptions();
        // 基础文件提供非敏感默认值，本地文件后加载并覆盖其中的同名字段。
        ApplyConfiguration(Path.Combine(_baseDirectory, BaseFileName), values, required: true);
        ApplyConfiguration(Path.Combine(_baseDirectory, LocalFileName), values, required: false);
        return values;
    }

    private void ApplyConfiguration(
        string path,
        MutableAliyunBailianOptions destination,
        bool required)
    {
        if (!File.Exists(path))
        {
            if (required)
            {
                throw new InvalidOperationException($"缺少应用配置文件：{Path.GetFileName(path)}。");
            }

            return;
        }

        try
        {
            var file = JsonSerializer.Deserialize<ApplicationConfigurationFile>(
                File.ReadAllText(path),
                _jsonOptions);
            var source = file?.AliyunBailian;
            if (source is null)
            {
                return;
            }

            destination.ApiKey = source.ApiKey ?? destination.ApiKey;
            destination.WorkspaceId = source.WorkspaceId ?? destination.WorkspaceId;
            destination.Region = source.Region ?? destination.Region;
            destination.Model = source.Model ?? destination.Model;
            destination.TranscriptionModel = source.TranscriptionModel ?? destination.TranscriptionModel;
            destination.SummaryModel = source.SummaryModel ?? destination.SummaryModel;
            destination.TextTranslationModel = source.TextTranslationModel ?? destination.TextTranslationModel;
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException(
                $"应用配置文件 {Path.GetFileName(path)} 不是有效的 JSON。",
                ex);
        }
    }

    private sealed class ApplicationConfigurationFile
    {
        public MutableAliyunBailianOptions? AliyunBailian { get; set; }
    }

    private sealed class MutableAliyunBailianOptions
    {
        public string? ApiKey { get; set; }
        public string? WorkspaceId { get; set; }
        public string? Region { get; set; }
        public string? Model { get; set; }
        public string? TranscriptionModel { get; set; }
        public string? SummaryModel { get; set; }
        public string? TextTranslationModel { get; set; }
    }
}
