namespace LingoCaption.Models;

public sealed class AliyunTextTranslationOptions
{
    public string ApiKey { get; init; } = string.Empty;
    public string Endpoint { get; init; } = string.Empty;
    public string WorkspaceId { get; init; } = string.Empty;
    public string Region { get; init; } = "cn-beijing";
    public string Model { get; init; } = "qwen-mt-flash";

    public Uri CreateEndpoint()
    {
        if (string.IsNullOrWhiteSpace(ApiKey))
            throw new InvalidOperationException("尚未配置阿里云百炼 API Key，请在左侧“API 配置”中填写，或配置 appsettings.local.json。");
        if (!AliyunBailianEndpoint.TryValidateApiKey(ApiKey, out _, out var apiKeyError))
            throw new InvalidOperationException(apiKeyError);
        if (string.IsNullOrWhiteSpace(Model))
            throw new InvalidOperationException("文本翻译缺少模型配置，请检查应用配置。");
        var resolved = AliyunBailianEndpoint.Resolve(Endpoint, WorkspaceId, Region);
        return new Uri($"https://{resolved.Host}/compatible-mode/v1/chat/completions");
    }
}
