namespace LingoCaption.Models;

/// <summary>建立阿里云百炼实时翻译连接所需的应用级配置。</summary>
public sealed class AliyunBailianOptions
{
    public string ApiKey { get; init; } = string.Empty;
    public string WorkspaceId { get; init; } = string.Empty;
    public string Region { get; init; } = "cn-beijing";
    public string Model { get; init; } = "qwen3.5-livetranslate-flash-realtime";

    public void Validate(string? sessionModel = null)
    {
        if (string.IsNullOrWhiteSpace(ApiKey))
        {
            throw new InvalidOperationException(
                "项目配置缺少阿里云百炼 API Key，请由开发者配置 appsettings.local.json。");
        }

        if (string.IsNullOrWhiteSpace(WorkspaceId))
        {
            throw new InvalidOperationException(
                "项目配置缺少阿里云百炼业务空间 ID，请由开发者配置 appsettings.local.json。");
        }

        if (Region is not ("cn-beijing" or "ap-southeast-1"))
        {
            throw new InvalidOperationException("阿里云百炼地域仅支持 cn-beijing 或 ap-southeast-1。");
        }

        if (string.IsNullOrWhiteSpace(sessionModel ?? Model))
        {
            throw new InvalidOperationException("实时会话模型名称无效。");
        }
    }

    public Uri CreateRealtimeEndpoint(string? sessionModel = null)
    {
        Validate(sessionModel);

        var model = sessionModel ?? Model;

        // 业务空间与地域共同组成专属 WebSocket 主机名，模型通过查询参数选择。
        var host = $"{WorkspaceId.Trim()}.{Region}.maas.aliyuncs.com";
        if (Uri.CheckHostName(host) == UriHostNameType.Unknown)
        {
            throw new InvalidOperationException("阿里云百炼业务空间 ID 格式无效。");
        }

        return new UriBuilder
        {
            Scheme = "wss",
            Host = host,
            Path = "/api-ws/v1/realtime",
            Query = $"model={Uri.EscapeDataString(model.Trim())}"
        }.Uri;
    }
}
