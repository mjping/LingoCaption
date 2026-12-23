using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using LingoCaption.Translation;

namespace LingoCaption.Tests;

public sealed class AliyunApiConnectionTestServiceTests
{
    [Theory]
    [InlineData(
        "https://llm-ege422gxipw24mlm.cn-beijing.maas.aliyuncs.com/compatible-mode/v1/chat/completions#",
        "https://llm-ege422gxipw24mlm.cn-beijing.maas.aliyuncs.com/compatible-mode/v1/models",
        "llm-ege422gxipw24mlm")]
    [InlineData(
        "https://dashscope-intl.aliyuncs.com/compatible-mode/v1",
        "https://dashscope-intl.aliyuncs.com/compatible-mode/v1/models",
        "dashscope-intl.aliyuncs.com")]
    public async Task TestAsync_SucceedsViaModelsEndpointWithoutConsumingTokens(
        string inputEndpoint,
        string expectedProbeUri,
        string expectedSummaryFragment)
    {
        var calls = 0;
        using var handler = new StubHandler((request, _) =>
        {
            calls++;
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal(expectedProbeUri, request.RequestUri!.AbsoluteUri);
            Assert.Equal("Bearer", request.Headers.Authorization!.Scheme);
            Assert.Equal("sk-valid-key", request.Headers.Authorization.Parameter);
            return Task.FromResult(JsonResponse(HttpStatusCode.OK, """{"object":"list","data":[{"id":"qwen-mt-flash"}]}"""));
        });
        using var client = new HttpClient(handler);
        var service = new AliyunApiConnectionTestService(client);

        var result = await service.TestAsync("  sk-valid-key  ", inputEndpoint);

        Assert.True(result.IsSuccess, result.Message);
        Assert.Equal(1, calls);
        Assert.NotNull(result.ElapsedMilliseconds);
        Assert.Contains(expectedSummaryFragment, result.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("sk-valid-key", result.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.MethodNotAllowed)]
    public async Task TestAsync_FallsBackToChatCompletionsWhenModelsEndpointUnavailable(
        HttpStatusCode modelsStatus)
    {
        var requests = new List<(HttpMethod Method, string Uri)>();
        using var handler = new StubHandler(async (request, _) =>
        {
            requests.Add((request.Method, request.RequestUri!.AbsoluteUri));
            if (request.Method == HttpMethod.Get)
            {
                return JsonResponse(modelsStatus, """{"error":{"message":"not found"}}""");
            }

            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            Assert.Equal("qwen-mt-flash", json.RootElement.GetProperty("model").GetString());
            return JsonResponse(
                HttpStatusCode.OK,
                """{"choices":[{"message":{"content":"你好"}}]}""");
        });
        using var client = new HttpClient(handler);
        var service = new AliyunApiConnectionTestService(client, () => "qwen-mt-flash");

        var result = await service.TestAsync(
            "sk-valid-key",
            "https://llm-ege422gxipw24mlm.cn-beijing.maas.aliyuncs.com/compatible-mode/v1/chat/completions#");

        Assert.True(result.IsSuccess, result.Message);
        Assert.Equal(2, requests.Count);
        Assert.Equal(
            (HttpMethod.Get, "https://llm-ege422gxipw24mlm.cn-beijing.maas.aliyuncs.com/compatible-mode/v1/models"),
            requests[0]);
        Assert.Equal(
            (HttpMethod.Post, "https://llm-ege422gxipw24mlm.cn-beijing.maas.aliyuncs.com/compatible-mode/v1/chat/completions"),
            requests[1]);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "401")]
    [InlineData(HttpStatusCode.Forbidden, "403")]
    [InlineData(HttpStatusCode.TooManyRequests, "429")]
    [InlineData(HttpStatusCode.ServiceUnavailable, "503")]
    public async Task TestAsync_ReportsHttpErrorsWithoutLeakingSecrets(
        HttpStatusCode statusCode,
        string expectedStatusText)
    {
        var calls = 0;
        const string secretKey = "sk-never-echo-this-secret";
        using var handler = new StubHandler((_, _) =>
        {
            calls++;
            return Task.FromResult(JsonResponse(
                statusCode,
                $$$"""{"error":{"message":"echo {{{secretKey}}} llm-secret-space"}}"""));
        });
        using var client = new HttpClient(handler);
        var service = new AliyunApiConnectionTestService(client);

        var result = await service.TestAsync(
            secretKey,
            "https://llm-secret-space.cn-beijing.maas.aliyuncs.com/compatible-mode/v1");

        Assert.False(result.IsSuccess);
        Assert.Equal(1, calls);
        Assert.Contains(expectedStatusText, result.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(secretKey, result.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("llm-secret-space", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TestAsync_RejectsNonJsonSuccessPayload()
    {
        using var handler = new StubHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("<html><body>captive portal</body></html>", Encoding.UTF8, "text/html")
        }));
        using var client = new HttpClient(handler);
        var service = new AliyunApiConnectionTestService(client);

        var result = await service.TestAsync(
            "sk-valid-key",
            "https://dashscope.aliyuncs.com/compatible-mode/v1");

        Assert.False(result.IsSuccess);
        Assert.Contains("非预期", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TestAsync_HandlesNetworkErrorAndTimeoutCleanly()
    {
        using var networkHandler = new StubHandler((_, _) =>
            throw new HttpRequestException("dns failed"));
        using var networkClient = new HttpClient(networkHandler);
        var networkService = new AliyunApiConnectionTestService(networkClient);

        var networkResult = await networkService.TestAsync(
            "sk-valid-key",
            "https://dashscope.aliyuncs.com/compatible-mode/v1");
        Assert.False(networkResult.IsSuccess);
        Assert.Contains("无法连接", networkResult.Message, StringComparison.Ordinal);

        using var slowHandler = new StubHandler(async (_, ct) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(5), ct);
            return JsonResponse(HttpStatusCode.OK, """{"data":[]}""");
        });
        using var slowClient = new HttpClient(slowHandler);
        var timeoutService = new AliyunApiConnectionTestService(
            slowClient,
            fallbackModelAccessor: null,
            timeout: TimeSpan.FromMilliseconds(50));

        var timeoutResult = await timeoutService.TestAsync(
            "sk-valid-key",
            "https://dashscope.aliyuncs.com/compatible-mode/v1");
        Assert.False(timeoutResult.IsSuccess);
        Assert.Contains("超时", timeoutResult.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TestAsync_PropagatesCallerCancellation()
    {
        using var cts = new CancellationTokenSource();
        using var handler = new StubHandler(async (_, ct) =>
        {
            cts.Cancel();
            await Task.Delay(TimeSpan.FromSeconds(5), ct);
            return JsonResponse(HttpStatusCode.OK, """{"data":[]}""");
        });
        using var client = new HttpClient(handler);
        var service = new AliyunApiConnectionTestService(client);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.TestAsync(
                "sk-valid-key",
                "https://dashscope.aliyuncs.com/compatible-mode/v1",
                cts.Token));
    }

    [Fact]
    public async Task TestAsync_InvalidInputsFailFastWithoutHttpRequest()
    {
        var calls = 0;
        using var handler = new StubHandler((_, _) =>
        {
            calls++;
            return Task.FromResult(JsonResponse(HttpStatusCode.OK, """{"data":[]}"""));
        });
        using var client = new HttpClient(handler);
        var service = new AliyunApiConnectionTestService(client);

        var missingKey = await service.TestAsync("", "https://dashscope.aliyuncs.com/compatible-mode/v1");
        var badEndpoint = await service.TestAsync("sk-valid", "https://example.com/v1");

        Assert.False(missingKey.IsSuccess);
        Assert.False(badEndpoint.IsSuccess);
        Assert.Equal(0, calls);
    }

    private static HttpResponseMessage JsonResponse(HttpStatusCode status, string json)
    {
        return new HttpResponseMessage(status)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
    }

    private sealed class StubHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) => handler(request, cancellationToken);
    }
}
