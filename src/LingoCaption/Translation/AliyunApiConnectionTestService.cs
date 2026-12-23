using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using LingoCaption.Models;

namespace LingoCaption.Translation;

/// <summary>
/// 通过轻量级百炼 OpenAI 兼容接口校验 API Key 与端点地址是否有效。
/// 优先请求零模型 token 消耗的 /compatible-mode/v1/models；若端点未开放该路径，回退到最小文本翻译探测。
/// </summary>
public sealed class AliyunApiConnectionTestService : IApiConnectionTestService
{
    private const int MaximumModelsResponseBytes = 2 * 1024 * 1024;
    private const int MaximumFallbackResponseBytes = 128 * 1024;
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(10);

    private readonly HttpClient _httpClient;
    private readonly Func<string> _fallbackModelAccessor;
    private readonly TimeSpan _timeout;

    public AliyunApiConnectionTestService(
        HttpClient httpClient,
        Func<string>? fallbackModelAccessor = null)
        : this(httpClient, fallbackModelAccessor, DefaultTimeout)
    {
    }

    internal AliyunApiConnectionTestService(
        HttpClient httpClient,
        Func<string>? fallbackModelAccessor,
        TimeSpan timeout)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        _httpClient = httpClient;
        _fallbackModelAccessor = fallbackModelAccessor ?? (() => "qwen-mt-flash");
        _timeout = timeout;
    }

    public async Task<ApiConnectionTestResult> TestAsync(
        string apiKey,
        string endpoint,
        CancellationToken cancellationToken = default)
    {
        if (!AliyunBailianEndpoint.TryValidateApiKey(apiKey, out var normalizedApiKey, out var apiKeyError))
        {
            return new ApiConnectionTestResult(false, apiKeyError);
        }

        if (!AliyunBailianEndpoint.TryParse(endpoint, out var parsedEndpoint, out var endpointError))
        {
            return new ApiConnectionTestResult(false, endpointError);
        }

        var stopwatch = Stopwatch.StartNew();
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(_timeout);

        try
        {
            var modelsUri = new Uri($"https://{parsedEndpoint!.Host}/compatible-mode/v1/models");
            var modelsResult = await ProbeModelsEndpointAsync(
                modelsUri,
                normalizedApiKey,
                parsedEndpoint,
                stopwatch,
                timeoutCts.Token);
            if (modelsResult is not null)
            {
                return modelsResult;
            }

            var completionsUri = new Uri($"https://{parsedEndpoint.Host}/compatible-mode/v1/chat/completions");
            return await ProbeChatCompletionsFallbackAsync(
                completionsUri,
                normalizedApiKey,
                parsedEndpoint,
                stopwatch,
                timeoutCts.Token);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return new ApiConnectionTestResult(
                false,
                $"连接超时（超过 {Math.Max(1, (int)Math.Round(_timeout.TotalSeconds))} 秒），请检查网络连接、代理设置或端点地址。");
        }
        catch (HttpRequestException)
        {
            return new ApiConnectionTestResult(
                false,
                "无法连接到阿里云百炼端点，请检查网络连接、代理设置或端点地址。");
        }
    }

    private async Task<ApiConnectionTestResult?> ProbeModelsEndpointAsync(
        Uri uri,
        string apiKey,
        AliyunBailianEndpoint parsedEndpoint,
        Stopwatch stopwatch,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        using var response = await _httpClient.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken);

        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
        {
            return null;
        }

        if (!response.IsSuccessStatusCode)
        {
            return CreateHttpErrorResult(response.StatusCode);
        }

        var payload = await ReadBoundedBytesAsync(
            response.Content,
            MaximumModelsResponseBytes,
            cancellationToken);
        if (payload is null || !IsValidModelsListPayload(payload))
        {
            return new ApiConnectionTestResult(
                false,
                "端点返回了非预期的响应格式，请确认地址及网络代理配置正确。");
        }

        stopwatch.Stop();
        var elapsed = stopwatch.ElapsedMilliseconds;
        return new ApiConnectionTestResult(
            true,
            $"连接测试通过（耗时 {elapsed} ms，{parsedEndpoint.SummaryDescription}）。",
            elapsed);
    }

    private async Task<ApiConnectionTestResult> ProbeChatCompletionsFallbackAsync(
        Uri uri,
        string apiKey,
        AliyunBailianEndpoint parsedEndpoint,
        Stopwatch stopwatch,
        CancellationToken cancellationToken)
    {
        var model = _fallbackModelAccessor();
        if (string.IsNullOrWhiteSpace(model))
        {
            model = "qwen-mt-flash";
        }

        var body = JsonSerializer.Serialize(new
        {
            model = model.Trim(),
            messages = new[] { new { role = "user", content = "hi" } },
            translation_options = new { source_lang = "English", target_lang = "Chinese" },
            stream = false
        });

        using var request = new HttpRequestMessage(HttpMethod.Post, uri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Content = new StringContent(body, Encoding.UTF8, "application/json");

        using var response = await _httpClient.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            return CreateHttpErrorResult(response.StatusCode);
        }

        var payload = await ReadBoundedBytesAsync(
            response.Content,
            MaximumFallbackResponseBytes,
            cancellationToken);
        if (payload is null || !IsValidChatCompletionPayload(payload))
        {
            return new ApiConnectionTestResult(
                false,
                "端点返回了非预期的响应格式，请确认地址及网络代理配置正确。");
        }

        stopwatch.Stop();
        var elapsed = stopwatch.ElapsedMilliseconds;
        return new ApiConnectionTestResult(
            true,
            $"连接测试通过（耗时 {elapsed} ms，{parsedEndpoint.SummaryDescription}）。",
            elapsed);
    }

    private static ApiConnectionTestResult CreateHttpErrorResult(HttpStatusCode statusCode)
    {
        // 不透出服务端原始响应体，防止回显或泄露 API Key / 业务空间信息。
        return statusCode switch
        {
            HttpStatusCode.Unauthorized => new ApiConnectionTestResult(
                false,
                "鉴权失败（HTTP 401）：API Key 无效、已过期，或与当前地域/业务空间不匹配。"),
            HttpStatusCode.Forbidden => new ApiConnectionTestResult(
                false,
                "权限不足（HTTP 403）：当前 API Key 无权访问该业务空间或接口。"),
            HttpStatusCode.NotFound => new ApiConnectionTestResult(
                false,
                "端点不可用（HTTP 404）：请检查业务空间 ID、地域及端点地址是否正确。"),
            HttpStatusCode.TooManyRequests => new ApiConnectionTestResult(
                false,
                "连接受限（HTTP 429）：服务端请求频率超限，请稍后重试。"),
            _ when (int)statusCode >= 500 => new ApiConnectionTestResult(
                false,
                $"阿里云百炼服务暂时不可用（HTTP {(int)statusCode}），请稍后重试。"),
            _ => new ApiConnectionTestResult(
                false,
                $"连接测试失败（HTTP {(int)statusCode}），请检查 API Key、端点地址与账号权限。")
        };
    }

    private static async Task<byte[]?> ReadBoundedBytesAsync(
        HttpContent content,
        int maximumBytes,
        CancellationToken cancellationToken)
    {
        await using var stream = await content.ReadAsStreamAsync(cancellationToken);
        using var buffer = new MemoryStream();
        var chunk = new byte[4096];
        int read;
        while ((read = await stream.ReadAsync(chunk, cancellationToken)) > 0)
        {
            if (buffer.Length + read > maximumBytes)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    private static bool IsValidModelsListPayload(byte[] payload)
    {
        try
        {
            using var document = JsonDocument.Parse(payload);
            return document.RootElement.ValueKind == JsonValueKind.Object
                   && document.RootElement.TryGetProperty("data", out var data)
                   && data.ValueKind == JsonValueKind.Array;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool IsValidChatCompletionPayload(byte[] payload)
    {
        try
        {
            using var document = JsonDocument.Parse(payload);
            return document.RootElement.ValueKind == JsonValueKind.Object
                   && document.RootElement.TryGetProperty("choices", out var choices)
                   && choices.ValueKind == JsonValueKind.Array
                   && choices.GetArrayLength() > 0;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
