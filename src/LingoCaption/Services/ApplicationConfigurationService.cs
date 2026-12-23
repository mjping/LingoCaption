using System.IO;
using System.Text.Json;
using LingoCaption.Models;

namespace LingoCaption.Services;

/// <summary>
/// 读取随应用发布的默认配置，并按优先级叠加本地配置文件与用户界面保存的加密凭据。
/// </summary>
public sealed class ApplicationConfigurationService
{
    private const string BaseFileName = "appsettings.json";
    private const string LocalFileName = "appsettings.local.json";

    private readonly string _baseDirectory;
    private readonly ApiCredentialService? _credentialService;
    private readonly JsonSerializerOptions _jsonOptions = new()
    {
        AllowTrailingCommas = true,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip
    };

    public ApplicationConfigurationService()
        : this(AppContext.BaseDirectory, new ApiCredentialService())
    {
    }

    public ApplicationConfigurationService(
        string? baseDirectory,
        ApiCredentialService? credentialService = null)
    {
        _baseDirectory = baseDirectory ?? AppContext.BaseDirectory;
        _credentialService = credentialService;
    }

    public AliyunBailianOptions LoadAliyunBailianOptions()
    {
        var values = LoadConfiguration();

        return new AliyunBailianOptions
        {
            ApiKey = values.ApiKey ?? string.Empty,
            Endpoint = values.Endpoint ?? string.Empty,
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
            Endpoint = values.Endpoint ?? string.Empty,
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
            Endpoint = values.Endpoint ?? string.Empty,
            WorkspaceId = values.WorkspaceId ?? string.Empty,
            Region = values.Region ?? "cn-beijing",
            Model = values.TextTranslationModel ?? "qwen-mt-flash"
        };
    }

    private MutableAliyunBailianOptions LoadConfiguration()
    {
        var values = new MutableAliyunBailianOptions();
        // 基础文件提供非敏感默认值，本地配置文件和用户界面加密凭据依次覆盖同名字段。
        ApplyConfiguration(Path.Combine(_baseDirectory, BaseFileName), values, required: true);
        ApplyConfiguration(Path.Combine(_baseDirectory, LocalFileName), values, required: false);
        ApplyUserCredentials(values);
        return values;
    }

    private void ApplyUserCredentials(MutableAliyunBailianOptions destination)
    {
        if (_credentialService is null)
        {
            return;
        }

        var credentials = _credentialService.Load();
        if (!credentials.HasAnyValue)
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(credentials.ApiKey))
        {
            destination.ApiKey = credentials.ApiKey.Trim();
        }

        if (!string.IsNullOrWhiteSpace(credentials.Endpoint))
        {
            destination.Endpoint = credentials.Endpoint.Trim();
            if (AliyunBailianEndpoint.TryParse(destination.Endpoint, out var parsed, out _))
            {
                destination.WorkspaceId = parsed!.WorkspaceId;
                destination.Region = parsed.Region;
            }
            else
            {
                destination.WorkspaceId = string.Empty;
            }
        }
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
            if (source.Endpoint is not null)
            {
                destination.Endpoint = source.Endpoint;
                if (!string.IsNullOrWhiteSpace(source.Endpoint)
                    && AliyunBailianEndpoint.TryParse(source.Endpoint, out var parsed, out _))
                {
                    destination.WorkspaceId = parsed!.WorkspaceId;
                    destination.Region = parsed.Region;
                }
            }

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
        public string? Endpoint { get; set; }
        public string? WorkspaceId { get; set; }
        public string? Region { get; set; }
        public string? Model { get; set; }
        public string? TranscriptionModel { get; set; }
        public string? SummaryModel { get; set; }
        public string? TextTranslationModel { get; set; }
    }
}
