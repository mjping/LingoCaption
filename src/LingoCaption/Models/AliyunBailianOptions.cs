namespace LingoCaption.Models;

/// <summary>建立阿里云百炼实时翻译连接所需的应用级配置。</summary>
public sealed class AliyunBailianOptions
{
    public string ApiKey { get; init; } = string.Empty;
    public string Endpoint { get; init; } = string.Empty;
    public string WorkspaceId { get; init; } = string.Empty;
    public string Region { get; init; } = "cn-beijing";
    public string Model { get; init; } = "qwen3.5-livetranslate-flash-realtime";

    public void Validate(string? sessionModel = null)
    {
        if (string.IsNullOrWhiteSpace(ApiKey))
        {
            throw new InvalidOperationException(
                "尚未配置阿里云百炼 API Key，请在左侧“API 配置”中填写，或配置 appsettings.local.json。");
        }

        if (!AliyunBailianEndpoint.TryValidateApiKey(ApiKey, out _, out var apiKeyError))
        {
            throw new InvalidOperationException(apiKeyError);
        }

        _ = AliyunBailianEndpoint.Resolve(Endpoint, WorkspaceId, Region);

        if (string.IsNullOrWhiteSpace(sessionModel ?? Model))
        {
            throw new InvalidOperationException("实时会话模型名称无效。");
        }
    }

    public Uri CreateRealtimeEndpoint(string? sessionModel = null)
    {
        Validate(sessionModel);

        var model = sessionModel ?? Model;
        var resolved = AliyunBailianEndpoint.Resolve(Endpoint, WorkspaceId, Region);

        return new UriBuilder
        {
            Scheme = "wss",
            Host = resolved.Host,
            Path = "/api-ws/v1/realtime",
            Query = $"model={Uri.EscapeDataString(model.Trim())}"
        }.Uri;
    }

    internal IEnumerable<string> GetRedactionValues()
    {
        if (!string.IsNullOrWhiteSpace(ApiKey))
        {
            yield return ApiKey.Trim();
        }

        if (!string.IsNullOrWhiteSpace(WorkspaceId))
        {
            yield return WorkspaceId.Trim();
        }

        if (AliyunBailianEndpoint.TryParse(Endpoint, out var parsed, out _)
            && !string.IsNullOrWhiteSpace(parsed!.WorkspaceId))
        {
            yield return parsed.WorkspaceId;
        }
    }
}
