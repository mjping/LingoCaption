using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using LingoCaption.Models;

namespace LingoCaption.Translation;

/// <summary>使用百炼临时存储和异步文件转写 API 生成完整时间轴转写。</summary>
public sealed class AliyunBatchSpeechTranscriptionService : IBatchSpeechTranscriptionService
{
    private const long MaximumUploadBytes = 1024L * 1024 * 1024;
    private const int MaximumUploadAttempts = 3;
    private static readonly TimeSpan DefaultPollInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan DefaultUploadRetryDelay = TimeSpan.FromSeconds(1);
    private static readonly Regex CurlProgressPattern = new(
        @"^\s*[#=Oo-]+\s+([0-9]+(?:\.[0-9]+)?)%\s*$",
        RegexOptions.CultureInvariant);

    private readonly Func<AliyunVideoSummaryOptions> _optionsAccessor;
    private readonly HttpClient _httpClient;
    private readonly TimeSpan _pollInterval;
    private readonly TimeSpan _uploadRetryDelay;
    private readonly bool _useWindowsCurlUpload;
    private volatile AliyunVideoSummaryOptions _activeOptions = new();

    public AliyunBatchSpeechTranscriptionService(
        AliyunVideoSummaryOptions options,
        HttpClient httpClient)
        : this(
            () => options,
            httpClient,
            DefaultPollInterval,
            DefaultUploadRetryDelay,
            useWindowsCurlUpload: true)
    {
        ArgumentNullException.ThrowIfNull(options);
    }

    public AliyunBatchSpeechTranscriptionService(
        Func<AliyunVideoSummaryOptions> optionsAccessor,
        HttpClient httpClient)
        : this(
            optionsAccessor,
            httpClient,
            DefaultPollInterval,
            DefaultUploadRetryDelay,
            useWindowsCurlUpload: true)
    {
    }

    internal AliyunBatchSpeechTranscriptionService(
        AliyunVideoSummaryOptions options,
        HttpClient httpClient,
        TimeSpan pollInterval)
        : this(
            () => options,
            httpClient,
            pollInterval,
            DefaultUploadRetryDelay,
            useWindowsCurlUpload: false)
    {
        ArgumentNullException.ThrowIfNull(options);
    }

    internal AliyunBatchSpeechTranscriptionService(
        AliyunVideoSummaryOptions options,
        HttpClient httpClient,
        TimeSpan pollInterval,
        TimeSpan uploadRetryDelay)
        : this(
            () => options,
            httpClient,
            pollInterval,
            uploadRetryDelay,
            useWindowsCurlUpload: false)
    {
        ArgumentNullException.ThrowIfNull(options);
    }

    private AliyunBatchSpeechTranscriptionService(
        Func<AliyunVideoSummaryOptions> optionsAccessor,
        HttpClient httpClient,
        TimeSpan pollInterval,
        TimeSpan uploadRetryDelay,
        bool useWindowsCurlUpload)
    {
        ArgumentNullException.ThrowIfNull(optionsAccessor);
        _optionsAccessor = optionsAccessor;
        _httpClient = httpClient;
        _pollInterval = pollInterval;
        _uploadRetryDelay = uploadRetryDelay;
        _useWindowsCurlUpload = useWindowsCurlUpload;
    }

    public async Task<IReadOnlyList<TranscriptSegment>> TranscribeAsync(
        string audioPath,
        IProgress<double?>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var options = _optionsAccessor();
        options.Validate();
        _activeOptions = options;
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
            var objectName = $"lingocaption-{Guid.NewGuid():N}{extension}";
            var key = $"{policy.UploadDirectory.TrimEnd('/')}/{objectName}";
            UploadAttemptResult uploadResult;
            try
            {
                uploadResult = _useWindowsCurlUpload
                    ? await UploadWithWindowsCurlAsync(
                        file,
                        policy,
                        key,
                        objectName,
                        progress,
                        cancellationToken)
                    : await UploadWithHttpClientAsync(
                        file,
                        policy,
                        key,
                        objectName,
                        progress,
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

            if (uploadResult.IsSuccess)
            {
                return $"oss://{key}";
            }

            if (attempt < MaximumUploadAttempts
                && IsRetryableUploadFailure(uploadResult.StatusCode, uploadResult.Detail))
            {
                continue;
            }

            var prefix = attempt > 1
                ? $"上传临时音频失败（已自动重试 {attempt - 1} 次）"
                : "上传临时音频失败";
            throw CreateProviderException(prefix, uploadResult.StatusCode, uploadResult.Detail);
        }

        throw CreateUploadTransportException(
            file,
            lastTransportError ?? new HttpRequestException("上传连接意外中断。"));
    }

    private async Task<UploadAttemptResult> UploadWithHttpClientAsync(
        FileInfo file,
        UploadPolicy policy,
        string key,
        string objectName,
        IProgress<double?>? progress,
        CancellationToken cancellationToken)
    {
        using var content = CreateUploadContent(file, policy, key, objectName, progress);
        using var uploadRequest = new HttpRequestMessage(HttpMethod.Post, policy.UploadHost)
        {
            Content = content,
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact
        };
        uploadRequest.Headers.ExpectContinue = true;
        using var uploadResponse = await _httpClient.SendAsync(
            uploadRequest,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken);
        var detail = uploadResponse.IsSuccessStatusCode
            ? string.Empty
            : await ReadProviderErrorDetailAsync(uploadResponse, cancellationToken);
        return new UploadAttemptResult(
            uploadResponse.IsSuccessStatusCode,
            uploadResponse.StatusCode,
            detail);
    }

    private async Task<UploadAttemptResult> UploadWithWindowsCurlAsync(
        FileInfo file,
        UploadPolicy policy,
        string key,
        string objectName,
        IProgress<double?>? progress,
        CancellationToken cancellationToken)
    {
        var curlPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.System),
            "curl.exe");
        if (!File.Exists(curlPath))
        {
            throw new HttpRequestException("系统未找到 Windows curl.exe，无法上传临时音频。");
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = curlPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        startInfo.ArgumentList.Add("--config");
        startInfo.ArgumentList.Add("-");

        using var process = new Process { StartInfo = startInfo };
        try
        {
            if (!process.Start())
            {
                throw new HttpRequestException("无法启动 Windows curl.exe。");
            }
        }
        catch (Exception ex) when (ex is not HttpRequestException)
        {
            throw new HttpRequestException("无法启动 Windows curl.exe。", ex);
        }

        using var cancellationRegistration = cancellationToken.Register(
            static state =>
            {
                try
                {
                    ((Process)state!).Kill(entireProcessTree: true);
                }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
                {
                }
            },
            process);
        var standardOutputTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var standardErrorTask = ReadCurlStandardErrorAsync(
            process.StandardError,
            value => progress?.Report(value * 0.45),
            cancellationToken);
        try
        {
            var configuration = BuildCurlConfiguration(file, policy, key, objectName);
            await process.StandardInput.WriteAsync(configuration.AsMemory(), cancellationToken);
            process.StandardInput.Close();
            await process.WaitForExitAsync(cancellationToken);
            var standardOutput = await standardOutputTask;
            var standardError = await standardErrorTask;
            var (statusCode, responseBody) = ParseCurlOutput(standardOutput);

            if (process.ExitCode != 0)
            {
                var detail = string.IsNullOrWhiteSpace(standardError)
                    ? $"Windows curl.exe 退出代码 {process.ExitCode}。"
                    : SanitizeUploadDetail(standardError, policy, key);
                throw new HttpRequestException(detail);
            }

            if (statusCode is null)
            {
                throw new HttpRequestException("Windows curl.exe 未返回有效的 HTTP 状态码。");
            }

            return new UploadAttemptResult(
                (int)statusCode is >= 200 and <= 299,
                statusCode.Value,
                SanitizeUploadDetail(responseBody, policy, key));
        }
        catch (OperationCanceledException)
        {
            TryKillProcess(process);
            throw;
        }
        catch
        {
            TryKillProcess(process);
            throw;
        }
    }

    private static string BuildCurlConfiguration(
        FileInfo file,
        UploadPolicy policy,
        string key,
        string objectName)
    {
        const string statusMarker = "__LINGOCAPTION_HTTP_STATUS__:";
        var builder = new StringBuilder();
        AppendCurlOption(builder, "url", policy.UploadHost.AbsoluteUri);
        AppendCurlFlag(builder, "location");
        AppendCurlFlag(builder, "progress-bar");
        AppendCurlFlag(builder, "show-error");
        AppendCurlOption(builder, "request", "POST");
        AppendCurlOption(builder, "output", "-");
        AppendCurlOption(builder, "write-out", $"\\n{statusMarker}%{{http_code}}");
        AppendCurlOption(builder, "connect-timeout", "30");
        AppendCurlOption(builder, "form-string", $"OSSAccessKeyId={policy.OssAccessKeyId}");
        AppendCurlOption(builder, "form-string", $"Signature={policy.Signature}");
        AppendCurlOption(builder, "form-string", $"policy={policy.Policy}");
        AppendCurlOption(builder, "form-string", $"x-oss-object-acl={policy.ObjectAcl}");
        AppendCurlOption(builder, "form-string", $"x-oss-forbid-overwrite={policy.ForbidOverwrite}");
        AppendCurlOption(builder, "form-string", $"key={key}");
        AppendCurlOption(builder, "form-string", "success_action_status=200");
        AppendCurlOption(
            builder,
            "form",
            $"file=@\"{file.FullName}\";type=audio/mp4;filename=\"{objectName}\"");
        return builder.ToString();
    }

    private static void AppendCurlFlag(StringBuilder builder, string name)
    {
        builder.Append(name).AppendLine();
    }

    private static void AppendCurlOption(StringBuilder builder, string name, string value)
    {
        builder.Append(name)
            .Append(" = \"")
            .Append(EscapeCurlConfigurationValue(value))
            .AppendLine("\"");
    }

    internal static string EscapeCurlConfigurationValue(string value)
    {
        return value.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal)
            .Replace("\r", "\\r", StringComparison.Ordinal)
            .Replace("\n", "\\n", StringComparison.Ordinal);
    }

    internal static (HttpStatusCode? StatusCode, string Body) ParseCurlOutput(string output)
    {
        const string statusMarker = "__LINGOCAPTION_HTTP_STATUS__:";
        var markerIndex = output.LastIndexOf(statusMarker, StringComparison.Ordinal);
        if (markerIndex < 0)
        {
            return (null, output.Trim());
        }

        var statusText = output[(markerIndex + statusMarker.Length)..].Trim();
        var body = output[..markerIndex].TrimEnd('\r', '\n');
        return int.TryParse(statusText, NumberStyles.None, CultureInfo.InvariantCulture, out var status)
            ? ((HttpStatusCode)status, body)
            : (null, body);
    }

    internal static async Task<string> ReadCurlStandardErrorAsync(
        TextReader reader,
        Action<double>? reportProgress,
        CancellationToken cancellationToken)
    {
        var detail = new StringBuilder();
        string? line;
        while ((line = await reader.ReadLineAsync(cancellationToken)) is not null)
        {
            var match = CurlProgressPattern.Match(line);
            if (match.Success
                && double.TryParse(
                    match.Groups[1].ValueSpan,
                    NumberStyles.AllowDecimalPoint,
                    CultureInfo.InvariantCulture,
                    out var percentage)
                && percentage is >= 0 and <= 100)
            {
                reportProgress?.Invoke(percentage / 100);
                continue;
            }

            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            if (detail.Length > 0)
            {
                detail.AppendLine();
            }

            detail.Append(line.Trim());
        }

        return detail.ToString();
    }

    private static void TryKillProcess(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
        {
        }
    }

    private string SanitizeUploadDetail(string value, UploadPolicy policy, string key)
    {
        return Sanitize(value)
            .Replace(policy.OssAccessKeyId, "***", StringComparison.Ordinal)
            .Replace(policy.Signature, "***", StringComparison.Ordinal)
            .Replace(policy.Policy, "***", StringComparison.Ordinal)
            .Replace(key, "***", StringComparison.Ordinal)
            .Trim();
    }

    private async Task<UploadPolicy> GetUploadPolicyAsync(CancellationToken cancellationToken)
    {
        using var policyRequest = CreateAuthorizedRequest(
            HttpMethod.Get,
            _activeOptions.CreateUploadPolicyEndpoint());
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
            _activeOptions.CreateTranscriptionEndpoint());
        request.Headers.Add("X-DashScope-Async", "enable");
        request.Headers.Add("X-DashScope-OssResourceResolve", "enable");
        request.Content = JsonContent.Create(new
        {
            model = _activeOptions.TranscriptionModel,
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
                () => CreateAuthorizedRequest(HttpMethod.Get, _activeOptions.CreateTaskEndpoint(taskId)),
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
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _activeOptions.ApiKey.Trim());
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
        foreach (var secret in _activeOptions.GetRedactionValues())
        {
            value = value.Replace(secret, "***", StringComparison.OrdinalIgnoreCase);
        }

        return value.Trim();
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

    private sealed record UploadAttemptResult(
        bool IsSuccess,
        HttpStatusCode StatusCode,
        string Detail);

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
