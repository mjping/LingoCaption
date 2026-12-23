namespace LingoCaption.Models;

/// <summary>表示经过解析和校验的阿里云百炼服务端点。</summary>
public sealed class AliyunBailianEndpoint
{
    private const string WorkspaceHostSuffix = ".maas.aliyuncs.com";
    private const string BeijingRegion = "cn-beijing";
    private const string SingaporeRegion = "ap-southeast-1";
    private const string StandardBeijingHost = "dashscope.aliyuncs.com";
    private const string StandardSingaporeHost = "dashscope-intl.aliyuncs.com";

    private AliyunBailianEndpoint(
        string host,
        string workspaceId,
        string region,
        bool isStandardEndpoint)
    {
        Host = host;
        WorkspaceId = workspaceId;
        Region = region;
        IsStandardEndpoint = isStandardEndpoint;
    }

    /// <summary>服务端点主机名（不含协议和路径）。</summary>
    public string Host { get; }

    /// <summary>业务空间 ID；使用标准公网端点时为空字符串。</summary>
    public string WorkspaceId { get; }

    /// <summary>阿里云百炼地域代码（cn-beijing 或 ap-southeast-1）。</summary>
    public string Region { get; }

    /// <summary>是否为标准公网端点（dashscope.aliyuncs.com / dashscope-intl.aliyuncs.com）。</summary>
    public bool IsStandardEndpoint { get; }

    /// <summary>用于视频总结临时音频上传策略请求的主机名。</summary>
    public string UploadPolicyHost => Region == BeijingRegion
        ? StandardBeijingHost
        : StandardSingaporeHost;

    /// <summary>适用于界面展示的摘要信息。</summary>
    public string SummaryDescription => IsStandardEndpoint
        ? $"标准端点 {Host} · 地域 {Region}"
        : $"业务空间 {WorkspaceId} · 地域 {Region}";

    /// <summary>根据当前主机名生成的默认兼容接口展示地址。</summary>
    public string DefaultDisplayUrl => $"https://{Host}/compatible-mode/v1/chat/completions";

    public static bool TryValidateApiKey(string? apiKey, out string normalizedApiKey, out string errorMessage)
    {
        normalizedApiKey = apiKey?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(normalizedApiKey))
        {
            errorMessage = "请填写阿里云百炼 API Key。";
            return false;
        }

        if (normalizedApiKey.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
        {
            errorMessage = "API Key 格式无效，请勿包含空格或换行。";
            return false;
        }

        errorMessage = string.Empty;
        return true;
    }

    public static bool TryParse(
        string? rawEndpoint,
        out AliyunBailianEndpoint? endpoint,
        out string errorMessage)
    {
        endpoint = null;
        var trimmed = rawEndpoint?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(trimmed))
        {
            errorMessage = "请填写阿里云百炼端点地址。";
            return false;
        }

        var candidate = trimmed;
        if (candidate.Contains("://", StringComparison.Ordinal))
        {
            if (!Uri.TryCreate(candidate, UriKind.Absolute, out var explicitUri))
            {
                errorMessage = "端点地址格式无效，请输入有效的 https:// 地址。";
                return false;
            }

            if (!string.Equals(explicitUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(explicitUri.Scheme, "wss", StringComparison.OrdinalIgnoreCase))
            {
                errorMessage = "端点地址必须使用 https:// 或 wss:// 安全连接。";
                return false;
            }

            return TryCreateFromUri(explicitUri, out endpoint, out errorMessage);
        }

        if (candidate.StartsWith("http:", StringComparison.OrdinalIgnoreCase)
            || candidate.StartsWith("ws:", StringComparison.OrdinalIgnoreCase))
        {
            errorMessage = "端点地址必须使用 https:// 或 wss:// 安全连接。";
            return false;
        }

        if (!Uri.TryCreate($"https://{candidate}", UriKind.Absolute, out var implicitUri))
        {
            errorMessage = "端点地址格式无效，请输入有效的 https:// 地址。";
            return false;
        }

        return TryCreateFromUri(implicitUri, out endpoint, out errorMessage);
    }

    public static AliyunBailianEndpoint Parse(string? rawEndpoint)
    {
        if (!TryParse(rawEndpoint, out var endpoint, out var errorMessage))
        {
            throw new InvalidOperationException(errorMessage);
        }

        return endpoint!;
    }

    public static AliyunBailianEndpoint Resolve(
        string? endpoint,
        string? workspaceId,
        string? region)
    {
        if (!string.IsNullOrWhiteSpace(endpoint))
        {
            return Parse(endpoint);
        }

        var trimmedWorkspaceId = workspaceId?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(trimmedWorkspaceId))
        {
            throw new InvalidOperationException(
                "尚未配置阿里云百炼端点地址，请在左侧“API 配置”中填写，或配置 appsettings.local.json。");
        }

        var normalizedRegion = region?.Trim().ToLowerInvariant() ?? string.Empty;
        if (!IsSupportedRegion(normalizedRegion))
        {
            throw new InvalidOperationException("阿里云百炼地域仅支持 cn-beijing 或 ap-southeast-1。");
        }

        if (!IsValidWorkspaceId(trimmedWorkspaceId))
        {
            throw new InvalidOperationException("阿里云百炼业务空间 ID 格式无效。");
        }

        var host = $"{trimmedWorkspaceId}.{normalizedRegion}{WorkspaceHostSuffix}";
        if (Uri.CheckHostName(host) == UriHostNameType.Unknown)
        {
            throw new InvalidOperationException("阿里云百炼业务空间 ID 格式无效。");
        }

        return new AliyunBailianEndpoint(host, trimmedWorkspaceId, normalizedRegion, isStandardEndpoint: false);
    }

    private static bool TryCreateFromUri(
        Uri uri,
        out AliyunBailianEndpoint? endpoint,
        out string errorMessage)
    {
        endpoint = null;
        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            errorMessage = "端点地址不能包含用户名或密码信息。";
            return false;
        }

        if (!uri.IsDefaultPort)
        {
            errorMessage = "端点地址不支持自定义端口，请直接填写阿里云百炼标准 HTTPS/WSS 地址。";
            return false;
        }

        var host = uri.IdnHost.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(host))
        {
            errorMessage = "端点地址缺少有效主机名。";
            return false;
        }

        if (host == StandardBeijingHost)
        {
            endpoint = new AliyunBailianEndpoint(host, string.Empty, BeijingRegion, isStandardEndpoint: true);
            errorMessage = string.Empty;
            return true;
        }

        if (host == StandardSingaporeHost)
        {
            endpoint = new AliyunBailianEndpoint(host, string.Empty, SingaporeRegion, isStandardEndpoint: true);
            errorMessage = string.Empty;
            return true;
        }

        if (host.EndsWith(WorkspaceHostSuffix, StringComparison.Ordinal))
        {
            var prefix = host[..^WorkspaceHostSuffix.Length];
            var labels = prefix.Split('.', StringSplitOptions.None);
            if (labels.Length != 2)
            {
                errorMessage = "百炼业务空间端点格式应为 https://<业务空间ID>.<地域>.maas.aliyuncs.com/...。";
                return false;
            }

            var workspaceId = labels[0];
            var region = labels[1];
            if (!IsValidWorkspaceId(workspaceId))
            {
                errorMessage = "端点地址中的阿里云百炼业务空间 ID 格式无效。";
                return false;
            }

            if (!IsSupportedRegion(region))
            {
                errorMessage = "阿里云百炼地域仅支持 cn-beijing 或 ap-southeast-1。";
                return false;
            }

            if (Uri.CheckHostName(host) == UriHostNameType.Unknown)
            {
                errorMessage = "端点地址主机名无效。";
                return false;
            }

            endpoint = new AliyunBailianEndpoint(host, workspaceId, region, isStandardEndpoint: false);
            errorMessage = string.Empty;
            return true;
        }

        errorMessage =
            "端点地址需为阿里云百炼地址，例如 https://<业务空间ID>.cn-beijing.maas.aliyuncs.com/compatible-mode/v1/chat/completions 或 https://dashscope.aliyuncs.com/compatible-mode/v1。";
        return false;
    }

    private static bool IsSupportedRegion(string region)
    {
        return region is BeijingRegion or SingaporeRegion;
    }

    private static bool IsValidWorkspaceId(string workspaceId)
    {
        return workspaceId.Length is > 0 and <= 63
               && workspaceId[0] != '-'
               && workspaceId[^1] != '-'
               && workspaceId.All(c => char.IsAsciiLetterOrDigit(c) || c == '-');
    }
}
