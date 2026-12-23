using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using LingoCaption.Models;

namespace LingoCaption.Translation;

public sealed class AliyunTextTranslationService : ITextTranslationService
{
    private readonly Func<AliyunTextTranslationOptions> _optionsAccessor;
    private readonly HttpClient _client;
    private int _requestCount;

    public AliyunTextTranslationService(AliyunTextTranslationOptions options, HttpClient client)
        : this(() => options, client)
    {
        ArgumentNullException.ThrowIfNull(options);
    }

    public AliyunTextTranslationService(
        Func<AliyunTextTranslationOptions> optionsAccessor,
        HttpClient client)
    {
        ArgumentNullException.ThrowIfNull(optionsAccessor);
        ArgumentNullException.ThrowIfNull(client);
        _optionsAccessor = optionsAccessor;
        _client = client;
    }

    public int RequestCount => Volatile.Read(ref _requestCount);

    public async Task<string> TranslateAsync(string text, string sourceLanguage, string targetLanguage, CancellationToken cancellationToken)
    {
        var options = _optionsAccessor();
        var endpoint = options.CreateEndpoint();
        var apiKey = options.ApiKey.Trim();
        var body = JsonSerializer.Serialize(new
        {
            model = options.Model,
            messages = new[] { new { role = "user", content = text } },
            translation_options = new { source_lang = LanguageName(sourceLanguage), target_lang = LanguageName(targetLanguage) },
            stream = false
        });
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
                request.Content = new StringContent(body, Encoding.UTF8, "application/json");
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(12));
                timeout.Token.ThrowIfCancellationRequested();
                Interlocked.Increment(ref _requestCount);
                using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                    throw new UnauthorizedAccessException("文本翻译鉴权失败，请检查百炼凭据及模型权限。");
                if (response.StatusCode == HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500)
                    throw new HttpRequestException("文本翻译服务暂时不可用。");
                if (!response.IsSuccessStatusCode)
                    throw new InvalidOperationException($"文本翻译请求失败（HTTP {(int)response.StatusCode}）。");
                await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
                // Never include provider response bodies or request headers in exceptions.
                using var buffer = new System.IO.MemoryStream();
                var bytes = new byte[4096];
                int count;
                while ((count = await stream.ReadAsync(bytes, timeout.Token)) > 0)
                {
                    if (buffer.Length + count > 128 * 1024) throw new InvalidOperationException("文本翻译响应过长。");
                    buffer.Write(bytes, 0, count);
                }
                using var json = JsonDocument.Parse(buffer.ToArray());
                if (!json.RootElement.TryGetProperty("choices", out var choices) || choices.GetArrayLength() == 0
                    || !choices[0].TryGetProperty("message", out var message)
                    || !message.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.String
                    || string.IsNullOrWhiteSpace(content.GetString()))
                    throw new InvalidOperationException("文本翻译返回了空结果。");
                return content.GetString()!.Trim();
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
            {
                if (attempt >= 2) throw new InvalidOperationException("文本翻译连接失败，已完成两次重试。");
                await Task.Delay(TimeSpan.FromMilliseconds(250 * (attempt + 1)), cancellationToken);
            }
            catch (JsonException) { throw new InvalidOperationException("文本翻译响应格式无效。"); }
        }
    }

    internal static string LanguageName(string code) => code.Split('-')[0].ToLowerInvariant() switch
    {
        "zh" or "yue" => "Chinese", "en" => "English", "ja" => "Japanese", "ko" => "Korean",
        "fr" => "French", "de" => "German", "es" => "Spanish", "ru" => "Russian",
        "pt" => "Portuguese", "it" => "Italian", "ar" => "Arabic", "hi" => "Hindi",
        "auto" or "und" or "" => "auto", _ => code
    };

    // HttpClient is owned by the composition root.
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
