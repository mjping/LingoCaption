namespace LingoCaption.Models;

public sealed class AliyunTextTranslationOptions
{
    public string ApiKey { get; init; } = string.Empty;
    public string WorkspaceId { get; init; } = string.Empty;
    public string Region { get; init; } = "cn-beijing";
    public string Model { get; init; } = "qwen-mt-flash";

    public Uri CreateEndpoint()
    {
        if (string.IsNullOrWhiteSpace(ApiKey) || string.IsNullOrWhiteSpace(WorkspaceId)
            || string.IsNullOrWhiteSpace(Model))
            throw new InvalidOperationException("文本翻译缺少百炼凭据或模型配置，请由开发者检查本地配置。");
        if (Region is not ("cn-beijing" or "ap-southeast-1")
            || WorkspaceId.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-'))
            throw new InvalidOperationException("文本翻译的业务空间或地域无效。");
        return new Uri($"https://{WorkspaceId}.{Region}.maas.aliyuncs.com/compatible-mode/v1/chat/completions");
    }
}
