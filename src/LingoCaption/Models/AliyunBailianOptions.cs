namespace LingoCaption.Models;

public sealed class AliyunBailianOptions
{
    public string ApiKey { get; init; } = string.Empty;
    public string WorkspaceId { get; init; } = string.Empty;
    public string Region { get; init; } = "cn-beijing";
    public string Model { get; init; } = "qwen3.5-livetranslate-flash-realtime";

    public void Validate()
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

        if (string.IsNullOrWhiteSpace(Model))
        {
            throw new InvalidOperationException("项目配置缺少阿里云百炼模型名称。");
        }
    }

    public Uri CreateRealtimeEndpoint()
    {
        Validate();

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
            Query = $"model={Uri.EscapeDataString(Model.Trim())}"
        }.Uri;
    }
}
