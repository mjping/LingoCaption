namespace LingoCaption.Models;

/// <summary>表示一次 API Key 与端点地址连通性测试的结果。</summary>
public sealed record ApiConnectionTestResult(
    bool IsSuccess,
    string Message,
    long? ElapsedMilliseconds = null);
