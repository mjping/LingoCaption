using System.Net;
using System.Net.Http;
using System.Text;
using LingoCaption.Models;
using LingoCaption.Services;
using LingoCaption.Translation;

namespace LingoCaption.Tests;

public sealed class ApplicationConfigurationServiceTests
{
    [Fact]
    public async Task OldLocalConfiguration_UsesNewModelDefaults()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"LingoCaption-Test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            await File.WriteAllTextAsync(
                Path.Combine(directory, "appsettings.json"),
                """
                {"AliyunBailian":{"Region":"cn-beijing","Model":"realtime-model"}}
                """);
            await File.WriteAllTextAsync(
                Path.Combine(directory, "appsettings.local.json"),
                """
                {"AliyunBailian":{"ApiKey":"test-key","WorkspaceId":"test-workspace"}}
                """);

            var options = new ApplicationConfigurationService(directory)
                .LoadAliyunVideoSummaryOptions();

            Assert.Equal("test-key", options.ApiKey);
            Assert.Equal("test-workspace", options.WorkspaceId);
            Assert.Equal("qwen3-asr-flash-filetrans", options.TranscriptionModel);
            Assert.Equal("qwen3.7-flash", options.SummaryModel);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task UserSavedCredentials_OverrideLocalFileAndFallbackAfterClear()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"LingoCaption-Test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            await File.WriteAllTextAsync(
                Path.Combine(directory, "appsettings.json"),
                """
                {"AliyunBailian":{"Region":"cn-beijing","Model":"realtime-model","TextTranslationModel":"qwen-mt-flash"}}
                """);
            await File.WriteAllTextAsync(
                Path.Combine(directory, "appsettings.local.json"),
                """
                {"AliyunBailian":{"ApiKey":"local-key","WorkspaceId":"local-workspace","Region":"cn-beijing"}}
                """);

            var credentials = new ApiCredentialService(Path.Combine(directory, "credentials.dat"));
            const string userEndpoint =
                "https://llm-ege422gxipw24mlm.ap-southeast-1.maas.aliyuncs.com/compatible-mode/v1/chat/completions#";
            credentials.Save(new ApiCredentials("sk-ui-key", userEndpoint));

            var config = new ApplicationConfigurationService(directory, credentials);
            var realtime = config.LoadAliyunBailianOptions();
            var text = config.LoadAliyunTextTranslationOptions();
            var summary = config.LoadAliyunVideoSummaryOptions();

            Assert.Equal("sk-ui-key", realtime.ApiKey);
            Assert.Equal(userEndpoint, realtime.Endpoint);
            Assert.Equal("llm-ege422gxipw24mlm", realtime.WorkspaceId);
            Assert.Equal("ap-southeast-1", realtime.Region);
            Assert.Equal(
                "wss://llm-ege422gxipw24mlm.ap-southeast-1.maas.aliyuncs.com/api-ws/v1/realtime?model=realtime-model",
                realtime.CreateRealtimeEndpoint().AbsoluteUri);
            Assert.Equal(
                "https://llm-ege422gxipw24mlm.ap-southeast-1.maas.aliyuncs.com/compatible-mode/v1/chat/completions",
                text.CreateEndpoint().AbsoluteUri);
            Assert.Equal(
                "https://dashscope-intl.aliyuncs.com/api/v1/uploads?action=getPolicy&model=qwen3-asr-flash-filetrans",
                summary.CreateUploadPolicyEndpoint().AbsoluteUri);

            credentials.Clear();
            var reverted = config.LoadAliyunBailianOptions();
            Assert.Equal("local-key", reverted.ApiKey);
            Assert.Equal("local-workspace", reverted.WorkspaceId);
            Assert.Equal("cn-beijing", reverted.Region);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task DynamicOptionsAccessor_UsesUpdatedCredentialsImmediately()
    {
        var currentOptions = new AliyunTextTranslationOptions
        {
            ApiKey = "sk-first",
            Endpoint = "https://llm-first.cn-beijing.maas.aliyuncs.com/compatible-mode/v1/chat/completions#"
        };
        var observedRequests = new List<(string Uri, string Auth)>();
        using var handler = new CaptureHandler((request, _) =>
        {
            observedRequests.Add((
                request.RequestUri!.AbsoluteUri,
                request.Headers.Authorization!.Parameter ?? string.Empty));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "{\"choices\":[{\"message\":{\"content\":\"你好\"}}]}",
                    Encoding.UTF8,
                    "application/json")
            });
        });
        using var client = new HttpClient(handler);
        await using var service = new AliyunTextTranslationService(() => currentOptions, client);

        Assert.Equal("你好", await service.TranslateAsync("Hello", "en", "zh", default));

        currentOptions = new AliyunTextTranslationOptions
        {
            ApiKey = "sk-second",
            Endpoint = "https://dashscope.aliyuncs.com/compatible-mode/v1/chat/completions#"
        };

        Assert.Equal("你好", await service.TranslateAsync("World", "en", "zh", default));

        Assert.Equal(2, observedRequests.Count);
        Assert.Equal(
            ("https://llm-first.cn-beijing.maas.aliyuncs.com/compatible-mode/v1/chat/completions", "sk-first"),
            observedRequests[0]);
        Assert.Equal(
            ("https://dashscope.aliyuncs.com/compatible-mode/v1/chat/completions", "sk-second"),
            observedRequests[1]);
    }

    private sealed class CaptureHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) => handler(request, cancellationToken);
    }
}
