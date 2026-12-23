namespace LingoCaption.Models;

/// <summary>用户在界面中保存的阿里云百炼 API Key 与端点地址。</summary>
public sealed record ApiCredentials(string ApiKey, string Endpoint)
{
    /// <summary>表示未配置任何界面凭据的空对象。</summary>
    public static ApiCredentials Empty { get; } = new(string.Empty, string.Empty);

    /// <summary>是否至少填写了 API Key 或端点地址中的一项。</summary>
    public bool HasAnyValue =>
        !string.IsNullOrWhiteSpace(ApiKey) || !string.IsNullOrWhiteSpace(Endpoint);
}
