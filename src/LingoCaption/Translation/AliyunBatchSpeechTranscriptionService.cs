using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.IO;
using System.Text.Json;
using LingoCaption.Models;

namespace LingoCaption.Translation;

/// <summary>使用百炼临时存储和异步文件转写 API 生成完整时间轴转写。</summary>
public sealed class AliyunBatchSpeechTranscriptionService : IBatchSpeechTranscriptionService
{
    private const long MaximumUploadBytes = 1024L * 1024 * 1024;
    private const int MaximumUploadAttempts = 3;
    private static readonly TimeSpan DefaultPollInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan DefaultUploadRetryDelay = TimeSpan.FromSeconds(1);

    private readonly AliyunVideoSummaryOptions _options;
    private readonly HttpClient _httpClient;
    private readonly TimeSpan _pollInterval;
    private readonly TimeSpan _uploadRetryDelay;

    public AliyunBatchSpeechTranscriptionService(
        AliyunVideoSummaryOptions options,
        HttpClient httpClient)
        : this(options, httpClient, DefaultPollInterval, DefaultUploadRetryDelay)
    {
    }

    internal AliyunBatchSpeechTranscriptionService(
        AliyunVideoSummaryOptions options,
        HttpClient httpClient,
        TimeSpan pollInterval)
        : this(options, httpClient, pollInterval, DefaultUploadRetryDelay)
    {
    }

    internal AliyunBatchSpeechTranscriptionService(
        AliyunVideoSummaryOptions options,
        HttpClient httpClient,
        TimeSpan pollInterval,
        TimeSpan uploadRetryDelay)
    {
        _options = options;
        _httpClient = httpClient;
        _pollInterval = pollInterval;
        _uploadRetryDelay = uploadRetryDelay;
    }

    public async Task<IReadOnlyList<TranscriptSegment>> TranscribeAsync(
        string audioPath,
        IProgress<double?>? progress = null,
        CancellationToken cancellationToken = default)
    {
        _options.Validate();
        var file = new FileInfo(audioPath);
        if (!file.Exists)
        {
            throw new FileNotFoundException("待转写的临时音频不存在。", audioPath);
        }

        if (file.Length > MaximumUploadBytes)
        {
            throw new InvalidOperationException("提取后的音频超过百炼临时存储 1 GB 限制。");
        }

        progress?.Report(0);
        var ossUrl = await UploadTemporaryFileAsync(file, progress, cancellationToken);
        progress?.Report(0.5);
        var taskId = await SubmitTranscriptionAsync(ossUrl, cancellationToken);
        progress?.Report(null);
        var resultUrl = await WaitForResultAsync(taskId, cancellationToken);
        var json = await DownloadResultAsync(resultUrl, cancellationToken);
        var segments = ParseTranscript(json);
        if (segments.Count == 0)
        {
            throw new InvalidOperationException("视频音轨中没有识别到可总结的语音内容。");
        }

        progress?.Report(1);
        return segments;
    }

    private async Task<string> UploadTemporaryFileAsync(
        FileInfo file,
        IProgress<double?>? progress,
        CancellationToken cancellationToken)
    {
        HttpRequestException? lastTransportError = null;
        for (var attempt = 1; attempt <= MaximumUploadAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (attempt > 1)
            {
                progress?.Report(0);
                await Task.Delay(
                    TimeSpan.FromTicks(_uploadRetryDelay.Ticks * (attempt - 1)),
                    cancellationToken);
            }

            var policy = await GetUploadPolicyAsync(cancellationToken);
            if (file.Length > policy.MaximumFileSizeBytes)
            {
                throw new InvalidOperationException(
                    $"提取后的音频超过百炼本次上传凭证允许的 {FormatFileSize(policy.MaximumFileSizeBytes)}。请缩短视频后重试。");
            }

            var extension = Path.GetExtension(file.Name);
            var objectName = $"{Path.GetFileNameWithoutExtension(file.Name)}-{Guid.NewGuid():N}{extension}";
            var key = $"{policy.UploadDirectory.TrimEnd('/')}/{objectName}";
            using var content = CreateUploadContent(file, policy, key, objectName, progress);
            using var uploadRequest = new HttpRequestMessage(HttpMethod.Post, policy.UploadHost)
            {
                Content = content
            };

            HttpResponseMessage uploadResponse;
            try
            {
                uploadResponse = await _httpClient.SendAsync(
                    uploadRequest,
                    HttpCompletionOption.ResponseHeadersRead,
                    cancellationToken);
            }
            catch (HttpRequestException ex) when (attempt < MaximumUploadAttempts)
            {
                lastTransportError = ex;
                continue;
            }
            catch (HttpRequestException ex)
            {
                throw CreateUploadTransportException(file, ex);
            }

            using (uploadResponse)
            {
                if (uploadResponse.IsSuccessStatusCode)
                {
                    return $"oss://{key}";
                }

                var detail = await ReadProviderErrorDetailAsync(uploadResponse, cancellationToken);
                if (attempt < MaximumUploadAttempts
                    && IsRetryableUploadFailure(uploadResponse.StatusCode, detail))
                {
                    continue;
                }

                var prefix = attempt > 1
                    ? $"上传临时音频失败（已自动重试 {attempt - 1} 次）"
                    : "上传临时音频失败";
                throw CreateProviderException(prefix, uploadResponse.StatusCode, detail);
            }
        }

        throw CreateUploadTransportException(
            file,
            lastTransportError ?? new HttpRequestException("上传连接意外中断。"));
    }

    private async Task<UploadPolicy> GetUploadPolicyAsync(CancellationToken cancellationToken)
    {
        using var policyRequest = CreateAuthorizedRequest(
            HttpMethod.Get,
            _options.CreateUploadPolicyEndpoint());
        using var policyResponse = await SendSafeRequestAsync(
            () => CloneRequest(policyRequest),
            cancellationToken);
        var policyJson = await ReadSuccessJsonAsync(policyResponse, cancellationToken);
        return ParseUploadPolicy(policyJson);
    }

    private static MultipartFormDataContent CreateUploadContent(
        FileInfo file,
        UploadPolicy policy,
        string key,
        string objectName,
        IProgress<double?>? progress)
    {
        var content = new MultipartFormDataContent();
        content.Add(new StringContent(policy.OssAccessKeyId), "OSSAccessKeyId");
        content.Add(new StringContent(policy.Signature), "Signature");
        content.Add(new StringContent(policy.Policy), "policy");
        content.Add(new StringContent(policy.ObjectAcl), "x-oss-object-acl");
        content.Add(new StringContent(policy.ForbidOverwrite), "x-oss-forbid-overwrite");
        content.Add(new StringContent(key), "key");
        content.Add(new StringContent("200"), "success_action_status");
        var fileContent = new ProgressFileContent(
            file.FullName,
            value => progress?.Report(value * 0.45));
        fileContent.Headers.ContentType = new MediaTypeHeaderValue("audio/mp4");
        content.Add(fileContent, "file", objectName);
        return content;
    }

    private InvalidOperationException CreateUploadTransportException(
        FileInfo file,
        HttpRequestException exception)
    {
        var detail = Sanitize(GetInnermostMessage(exception));
        if (detail.Length > 240)
        {
            detail = detail[..240];
        }

        var message = $"上传临时音频时网络连接中断，重新获取凭证并自动重试 {MaximumUploadAttempts - 1} 次后仍未成功。"
                      + $"音频大小约 {FormatFileSize(file.Length)}；请检查网络、代理或 VPN 后重新处理。";
        if (!string.IsNullOrWhiteSpace(detail)
            && !string.Equals(detail, "Error while copying content to a stream.", StringComparison.OrdinalIgnoreCase))
        {
            message += $" 系统原因：{detail}";
        }

        return new InvalidOperationException(message, exception);
    }

    private static string GetInnermostMessage(Exception exception)
    {
        var current = exception;
        while (current.InnerException is not null)
        {
            current = current.InnerException;
        }

        return current.Message;
    }

    private static string FormatFileSize(long bytes)
    {
        return bytes >= 1024L * 1024 * 1024
            ? $"{bytes / (1024d * 1024 * 1024):0.00} GB"
            : $"{bytes / (1024d * 1024):0.0} MB";
    }

    private static bool IsRetryableUploadFailure(HttpStatusCode statusCode, string detail)
    {
        return IsTransient(statusCode)
               || (statusCode == HttpStatusCode.Forbidden
                   && detail.Contains("Policy expired", StringComparison.OrdinalIgnoreCase));
    }

    private async Task<string> SubmitTranscriptionAsync(
        string ossUrl,
        CancellationToken cancellationToken)
    {
        using var request = CreateAuthorizedRequest(
            HttpMethod.Post,
            _options.CreateTranscriptionEndpoint());
        request.Headers.Add("X-DashScope-Async", "enable");
        request.Headers.Add("X-DashScope-OssResourceResolve", "enable");
        request.Content = JsonContent.Create(new
        {
            model = _options.TranscriptionModel,
            input = new { file_url = ossUrl },
            parameters = new
            {
                channel_id = new[] { 0 },
                enable_itn = true,
                enable_words = false
            }
        });

        // 提交是否已被服务端接受在网络超时时不可判定，因此此 POST 不做自动重试。
        using var response = await _httpClient.SendAsync(request, cancellationToken);
        var json = await ReadSuccessJsonAsync(response, cancellationToken);
        using var document = JsonDocument.Parse(json);
        var taskId = ReadString(document.RootElement.GetProperty("output"), "task_id");
        if (string.IsNullOrWhiteSpace(taskId))
        {
            throw new InvalidOperationException("百炼未返回转写任务 ID。");
        }

        return taskId;
    }

    private async Task<Uri> WaitForResultAsync(
        string taskId,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var response = await SendSafeRequestAsync(
                () => CreateAuthorizedRequest(HttpMethod.Get, _options.CreateTaskEndpoint(taskId)),
                cancellationToken);
            var json = await ReadSuccessJsonAsync(response, cancellationToken);
            using var document = JsonDocument.Parse(json);
            var output = document.RootElement.GetProperty("output");
            var status = ReadString(output, "task_status");
            switch (status)
            {
                case "SUCCEEDED":
                    var url = output.GetProperty("result").GetProperty("transcription_url").GetString();
                    if (!Uri.TryCreate(url, UriKind.Absolute, out var resultUrl))
                    {
                        throw new InvalidOperationException("百炼返回的转写结果地址无效。");
                    }

                    return resultUrl;

                case "FAILED":
                case "UNKNOWN":
                    var message = Sanitize(ReadString(output, "message"));
                    throw new InvalidOperationException(
                        string.IsNullOrWhiteSpace(message)
                            ? "百炼视频转写任务失败。"
                            : $"百炼视频转写任务失败：{message}");

                case "PENDING":
                case "RUNNING":
                    await Task.Delay(_pollInterval, cancellationToken);
                    break;

                default:
                    throw new InvalidOperationException($"百炼返回未知的转写任务状态：{status}");
            }
        }
    }

    private async Task<string> DownloadResultAsync(
        Uri resultUrl,
        CancellationToken cancellationToken)
    {
        using var response = await SendSafeRequestAsync(
            () => new HttpRequestMessage(HttpMethod.Get, resultUrl),
            cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw await CreateProviderExceptionAsync("下载转写结果失败", response, cancellationToken);
        }

        return await response.Content.ReadAsStringAsync(cancellationToken);
    }

    internal static IReadOnlyList<TranscriptSegment> ParseTranscript(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (!root.TryGetProperty("transcripts", out var transcripts)
            || transcripts.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var segments = new List<TranscriptSegment>();
        foreach (var transcript in transcripts.EnumerateArray())
        {
            if (!transcript.TryGetProperty("sentences", out var sentences)
                || sentences.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            foreach (var sentence in sentences.EnumerateArray())
            {
                var text = ReadString(sentence, "text").Trim();
                if (string.IsNullOrWhiteSpace(text))
                {
                    continue;
                }

                var begin = ReadInt64(sentence, "begin_time");
                var end = Math.Max(begin, ReadInt64(sentence, "end_time"));
                segments.Add(new TranscriptSegment(
                    TimeSpan.FromMilliseconds(begin),
                    TimeSpan.FromMilliseconds(end),
                    ReadString(sentence, "language"),
                    text));
            }
        }

        return segments.OrderBy(segment => segment.Start).ThenBy(segment => segment.End).ToArray();
    }

    private HttpRequestMessage CreateAuthorizedRequest(HttpMethod method, Uri uri)
    {
        var request = new HttpRequestMessage(method, uri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _options.ApiKey);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return request;
    }

    private async Task<HttpResponseMessage> SendSafeRequestAsync(
        Func<HttpRequestMessage> requestFactory,
        CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            using var request = requestFactory();
            HttpResponseMessage response;
            try
            {
                response = await _httpClient.SendAsync(
                    request,
                    HttpCompletionOption.ResponseHeadersRead,
                    cancellationToken);
            }
            catch (HttpRequestException) when (attempt < 3)
            {
                await Task.Delay(TimeSpan.FromSeconds(attempt), cancellationToken);
                continue;
            }

            if (attempt < 3 && IsTransient(response.StatusCode))
            {
                var delay = response.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(attempt);
                response.Dispose();
                await Task.Delay(delay, cancellationToken);
                continue;
            }

            return response;
        }
    }

    private async Task<string> ReadSuccessJsonAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        if (!response.IsSuccessStatusCode)
        {
            throw await CreateProviderExceptionAsync("百炼请求失败", response, cancellationToken);
        }

        return await response.Content.ReadAsStringAsync(cancellationToken);
    }

    private async Task<InvalidOperationException> CreateProviderExceptionAsync(
        string prefix,
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        var detail = await ReadProviderErrorDetailAsync(response, cancellationToken);
        return CreateProviderException(prefix, response.StatusCode, detail);
    }

    private async Task<string> ReadProviderErrorDetailAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        var detail = Sanitize(await response.Content.ReadAsStringAsync(cancellationToken));
        if (detail.Length > 500)
        {
            detail = detail[..500];
        }

        return detail;
    }

    private static InvalidOperationException CreateProviderException(
        string prefix,
        HttpStatusCode statusCode,
        string detail)
    {
        return new InvalidOperationException(
            string.IsNullOrWhiteSpace(detail)
                ? $"{prefix}（HTTP {(int)statusCode}）。"
                : $"{prefix}（HTTP {(int)statusCode}）：{detail}");
    }

    private static UploadPolicy ParseUploadPolicy(string json)
    {
        using var document = JsonDocument.Parse(json);
        var data = document.RootElement.GetProperty("data");
        var policy = ReadString(data, "policy");
        var signature = ReadString(data, "signature");
        var uploadDirectory = ReadString(data, "upload_dir");
        var uploadHostText = ReadString(data, "upload_host");
        var accessKeyId = ReadString(data, "oss_access_key_id");
        var objectAcl = ReadString(data, "x_oss_object_acl");
        var forbidOverwrite = ReadString(data, "x_oss_forbid_overwrite");
        var maximumFileSizeMb = ReadInt64(data, "max_file_size_mb");
        if (string.IsNullOrWhiteSpace(policy)
            || string.IsNullOrWhiteSpace(signature)
            || string.IsNullOrWhiteSpace(uploadDirectory)
            || !Uri.TryCreate(uploadHostText, UriKind.Absolute, out var uploadHost)
            || uploadHost.Scheme != Uri.UriSchemeHttps
            || string.IsNullOrWhiteSpace(accessKeyId)
            || string.IsNullOrWhiteSpace(objectAcl)
            || string.IsNullOrWhiteSpace(forbidOverwrite))
        {
            throw new InvalidOperationException("百炼返回了无效的临时文件上传凭证。");
        }

        return new UploadPolicy(
            policy,
            signature,
            uploadDirectory,
            uploadHost,
            accessKeyId,
            objectAcl,
            forbidOverwrite,
            maximumFileSizeMb > 0
                ? checked(maximumFileSizeMb * 1024 * 1024)
                : MaximumUploadBytes);
    }

    private string Sanitize(string value)
    {
        return value
            .Replace(_options.ApiKey, "***", StringComparison.Ordinal)
            .Replace(_options.WorkspaceId, "***", StringComparison.OrdinalIgnoreCase)
            .Trim();
    }

    private static bool IsTransient(HttpStatusCode statusCode)
    {
        return statusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests
               || (int)statusCode >= 500;
    }

    private static HttpRequestMessage CloneRequest(HttpRequestMessage source)
    {
        var clone = new HttpRequestMessage(source.Method, source.RequestUri);
        foreach (var header in source.Headers)
        {
            clone.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }

        return clone;
    }

    private static string ReadString(JsonElement element, string propertyName)
    {
        return element.TryGetProperty(propertyName, out var value)
            ? value.GetString() ?? string.Empty
            : string.Empty;
    }

    private static long ReadInt64(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out var value))
        {
            return 0;
        }

        if (value.TryGetInt64(out var numericResult))
        {
            return numericResult;
        }

        return value.ValueKind == JsonValueKind.String
               && long.TryParse(value.GetString(), out var stringResult)
            ? stringResult
            : 0;
    }

    private sealed record UploadPolicy(
        string Policy,
        string Signature,
        string UploadDirectory,
        Uri UploadHost,
        string OssAccessKeyId,
        string ObjectAcl,
        string ForbidOverwrite,
        long MaximumFileSizeBytes);

    private sealed class ProgressFileContent(
        string path,
        Action<double> reportProgress) : HttpContent
    {
        private readonly long _length = new FileInfo(path).Length;

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            return SerializeToStreamAsync(stream, context, CancellationToken.None);
        }

        protected override async Task SerializeToStreamAsync(
            Stream stream,
            TransportContext? context,
            CancellationToken cancellationToken)
        {
            await using var source = File.OpenRead(path);
            var buffer = new byte[128 * 1024];
            long written = 0;
            int read;
            while ((read = await source.ReadAsync(buffer, cancellationToken)) > 0)
            {
                await stream.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                written += read;
                reportProgress(_length == 0 ? 1 : (double)written / _length);
            }
        }

        protected override bool TryComputeLength(out long length)
        {
            length = _length;
            return true;
        }
    }
}
