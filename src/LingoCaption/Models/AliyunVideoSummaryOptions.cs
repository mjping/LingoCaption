namespace LingoCaption.Models;

/// <summary>阿里云百炼离线转写和文本总结所需的应用级配置。</summary>
public sealed class AliyunVideoSummaryOptions
{
    public string ApiKey { get; init; } = string.Empty;
    public string WorkspaceId { get; init; } = string.Empty;
    public string Region { get; init; } = "cn-beijing";
    public string TranscriptionModel { get; init; } = "qwen3-asr-flash-filetrans";
    public string SummaryModel { get; init; } = "qwen3.7-flash";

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

        if (string.IsNullOrWhiteSpace(TranscriptionModel)
            || string.IsNullOrWhiteSpace(SummaryModel))
        {
            throw new InvalidOperationException("视频总结模型配置无效。");
        }

        _ = CreateWorkspaceEndpoint("/");
    }

    public Uri CreateUploadPolicyEndpoint()
    {
        Validate();
        var host = Region == "cn-beijing"
            ? "dashscope.aliyuncs.com"
            : "dashscope-intl.aliyuncs.com";
        return new UriBuilder(Uri.UriSchemeHttps, host)
        {
            Path = "/api/v1/uploads",
            Query = $"action=getPolicy&model={Uri.EscapeDataString(TranscriptionModel)}"
        }.Uri;
    }

    public Uri CreateTranscriptionEndpoint()
    {
        Validate();
        return CreateWorkspaceEndpoint("/api/v1/services/audio/asr/transcription");
    }

    public Uri CreateTaskEndpoint(string taskId)
    {
        Validate();
        ArgumentException.ThrowIfNullOrWhiteSpace(taskId);
        return CreateWorkspaceEndpoint($"/api/v1/tasks/{Uri.EscapeDataString(taskId)}");
    }

    public Uri CreateSummaryEndpoint()
    {
        Validate();
        return CreateWorkspaceEndpoint("/compatible-mode/v1/chat/completions");
    }

    private Uri CreateWorkspaceEndpoint(string path)
    {
        var host = $"{WorkspaceId.Trim()}.{Region}.maas.aliyuncs.com";
        if (Uri.CheckHostName(host) == UriHostNameType.Unknown)
        {
            throw new InvalidOperationException("阿里云百炼业务空间 ID 格式无效。");
        }

        return new UriBuilder(Uri.UriSchemeHttps, host) { Path = path }.Uri;
    }
}
