namespace LingoCaption.Models;

/// <summary>阿里云百炼离线转写和文本总结所需的应用级配置。</summary>
public sealed class AliyunVideoSummaryOptions
{
    public string ApiKey { get; init; } = string.Empty;
    public string Endpoint { get; init; } = string.Empty;
    public string WorkspaceId { get; init; } = string.Empty;
    public string Region { get; init; } = "cn-beijing";
    public string TranscriptionModel { get; init; } = "qwen3-asr-flash-filetrans";
    public string SummaryModel { get; init; } = "qwen3.7-flash";

    public void Validate()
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

        if (string.IsNullOrWhiteSpace(TranscriptionModel)
            || string.IsNullOrWhiteSpace(SummaryModel))
        {
            throw new InvalidOperationException("视频总结模型配置无效。");
        }
    }

    public Uri CreateUploadPolicyEndpoint()
    {
        Validate();
        var resolved = AliyunBailianEndpoint.Resolve(Endpoint, WorkspaceId, Region);
        return new UriBuilder(Uri.UriSchemeHttps, resolved.UploadPolicyHost)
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

    private Uri CreateWorkspaceEndpoint(string path)
    {
        var resolved = AliyunBailianEndpoint.Resolve(Endpoint, WorkspaceId, Region);
        return new UriBuilder(Uri.UriSchemeHttps, resolved.Host) { Path = path }.Uri;
    }
}
