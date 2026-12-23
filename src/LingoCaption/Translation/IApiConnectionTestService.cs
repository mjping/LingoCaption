using LingoCaption.Models;

namespace LingoCaption.Translation;

/// <summary>校验阿里云百炼 API Key 与端点地址是否可连通并鉴权通过的抽象服务。</summary>
public interface IApiConnectionTestService
{
    Task<ApiConnectionTestResult> TestAsync(
        string apiKey,
        string endpoint,
        CancellationToken cancellationToken = default);
}
