using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using LingoCaption.Models;
using LingoCaption.Translation;

namespace LingoCaption.Tests;

public sealed class AliyunTextTranslationServiceTests
{
    private static AliyunTextTranslationOptions Options => new() { ApiKey = "test-key-never-return", WorkspaceId = "test-space" };

    [Fact]
    public async Task Request_UsesWorkspaceEndpointAndSingleUserMessage()
    {
        using var handler = new Handler(async (request, _) =>
        {
            Assert.Equal("https://test-space.cn-beijing.maas.aliyuncs.com/compatible-mode/v1/chat/completions", request.RequestUri!.AbsoluteUri);
            Assert.Equal("Bearer", request.Headers.Authorization!.Scheme);
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            Assert.Equal("qwen-mt-flash", json.RootElement.GetProperty("model").GetString());
            Assert.Equal(1, json.RootElement.GetProperty("messages").GetArrayLength());
            Assert.Equal("English", json.RootElement.GetProperty("translation_options").GetProperty("source_lang").GetString());
            Assert.Equal("Chinese", json.RootElement.GetProperty("translation_options").GetProperty("target_lang").GetString());
            return Response(HttpStatusCode.OK, "{\"choices\":[{\"message\":{\"content\":\"你好\"}}]}");
        });
        using var client = new HttpClient(handler);
        await using var service = new AliyunTextTranslationService(Options, client);
        Assert.Equal("你好", await service.TranslateAsync("Hello", "en-US", "zh", default));
    }

    [Fact]
    public async Task RateLimit_RetriesAtMostTwice()
    {
        var calls = 0;
        using var handler = new Handler((_, _) => { calls++; return Task.FromResult(Response(HttpStatusCode.TooManyRequests, "sensitive provider body")); });
        using var client = new HttpClient(handler);
        await using var service = new AliyunTextTranslationService(Options, client);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => service.TranslateAsync("hello", "en", "zh", default));
        Assert.Equal(3, calls); Assert.Equal(3, service.RequestCount);
        Assert.DoesNotContain("sensitive", error.ToString());
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task Authentication_DoesNotRetryOrExposeProviderBody(HttpStatusCode status)
    {
        var calls = 0;
        using var handler = new Handler((_, _) => { calls++; return Task.FromResult(Response(status, Options.ApiKey)); });
        using var client = new HttpClient(handler);
        await using var service = new AliyunTextTranslationService(Options, client);
        var error = await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.TranslateAsync("hello", "en", "zh", default));
        Assert.Equal(1, calls); Assert.DoesNotContain(Options.ApiKey, error.ToString());
    }

    [Fact]
    public async Task Cancellation_DoesNotRetry()
    {
        var calls = 0;
        using var cancellation = new CancellationTokenSource();
        using var handler = new Handler(async (_, token) => { calls++; cancellation.Cancel(); await Task.Delay(1000, token); return Response(HttpStatusCode.OK, ""); });
        using var client = new HttpClient(handler);
        await using var service = new AliyunTextTranslationService(Options, client);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.TranslateAsync("hello", "en", "zh", cancellation.Token));
        Assert.Equal(1, calls);
    }

    private static HttpResponseMessage Response(HttpStatusCode status, string content) => new(status)
    { Content = new StringContent(content, Encoding.UTF8, "application/json") };

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => handler(request, cancellationToken);
    }
}
