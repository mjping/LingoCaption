using System.Net;
using System.Net.Http;
using System.Text;
using LingoCaption.Models;
using LingoCaption.Translation;

namespace LingoCaption.Tests;

public sealed class AliyunBailianEndpointTests
{
    [Theory]
    [InlineData(
        "https://llm-ege422gxipw24mlm.cn-beijing.maas.aliyuncs.com/compatible-mode/v1/chat/completions#",
        "llm-ege422gxipw24mlm.cn-beijing.maas.aliyuncs.com",
        "llm-ege422gxipw24mlm",
        "cn-beijing",
        false)]
    [InlineData(
        "https://llm-ege422gxipw24mlm.cn-beijing.maas.aliyuncs.com/compatible-mode/v1",
        "llm-ege422gxipw24mlm.cn-beijing.maas.aliyuncs.com",
        "llm-ege422gxipw24mlm",
        "cn-beijing",
        false)]
    [InlineData(
        "wss://llm-abc123.ap-southeast-1.maas.aliyuncs.com/api-ws/v1/realtime?model=test",
        "llm-abc123.ap-southeast-1.maas.aliyuncs.com",
        "llm-abc123",
        "ap-southeast-1",
        false)]
    [InlineData(
        "llm-abc123.cn-beijing.maas.aliyuncs.com/compatible-mode/v1/chat/completions#",
        "llm-abc123.cn-beijing.maas.aliyuncs.com",
        "llm-abc123",
        "cn-beijing",
        false)]
    [InlineData(
        "https://dashscope.aliyuncs.com/compatible-mode/v1/chat/completions#",
        "dashscope.aliyuncs.com",
        "",
        "cn-beijing",
        true)]
    [InlineData(
        "https://dashscope-intl.aliyuncs.com/compatible-mode/v1",
        "dashscope-intl.aliyuncs.com",
        "",
        "ap-southeast-1",
        true)]
    public void TryParse_AcceptsSupportedWorkspaceAndStandardEndpoints(
        string input,
        string expectedHost,
        string expectedWorkspaceId,
        string expectedRegion,
        bool expectedIsStandard)
    {
        var parsedOk = AliyunBailianEndpoint.TryParse(input, out var endpoint, out var error);

        Assert.True(parsedOk, error);
        Assert.NotNull(endpoint);
        Assert.Equal(expectedHost, endpoint!.Host);
        Assert.Equal(expectedWorkspaceId, endpoint.WorkspaceId);
        Assert.Equal(expectedRegion, endpoint.Region);
        Assert.Equal(expectedIsStandard, endpoint.IsStandardEndpoint);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("http://llm-abc.cn-beijing.maas.aliyuncs.com/compatible-mode/v1")]
    [InlineData("ws://dashscope.aliyuncs.com/api-ws/v1/realtime")]
    [InlineData("https://example.com/v1/chat/completions")]
    [InlineData("https://llm-abc.us-west-1.maas.aliyuncs.com/v1")]
    [InlineData("https://user:pass@dashscope.aliyuncs.com/v1")]
    [InlineData("https://dashscope.aliyuncs.com:8443/v1")]
    [InlineData("https://-bad.cn-beijing.maas.aliyuncs.com/v1")]
    [InlineData("https://a.b.cn-beijing.maas.aliyuncs.com/v1")]
    public void TryParse_RejectsInvalidOrUnsupportedEndpoints(string input)
    {
        var parsedOk = AliyunBailianEndpoint.TryParse(input, out var endpoint, out var error);

        Assert.False(parsedOk);
        Assert.Null(endpoint);
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Theory]
    [InlineData("sk-test-123", true)]
    [InlineData("  sk-test-123  ", true)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData("sk-test 123", false)]
    [InlineData("sk-test\r\n123", false)]
    public void TryValidateApiKey_ValidatesFormat(string input, bool expectedValid)
    {
        var valid = AliyunBailianEndpoint.TryValidateApiKey(input, out var normalized, out var error);

        Assert.Equal(expectedValid, valid);
        if (expectedValid)
        {
            Assert.Equal(input.Trim(), normalized);
            Assert.Equal(string.Empty, error);
        }
        else
        {
            Assert.False(string.IsNullOrWhiteSpace(error));
        }
    }

    [Fact]
    public void Options_BuildExpectedEndpoints_FromWorkspaceAndStandardUrls()
    {
        const string workspaceUrl =
            "https://llm-ege422gxipw24mlm.cn-beijing.maas.aliyuncs.com/compatible-mode/v1/chat/completions#";
        const string standardIntlUrl =
            "https://dashscope-intl.aliyuncs.com/compatible-mode/v1/chat/completions#";

        var realtimeWorkspace = new AliyunBailianOptions
        {
            ApiKey = "sk-test",
            Endpoint = workspaceUrl,
            Model = "qwen3.5-livetranslate-flash-realtime"
        };
        Assert.Equal(
            "wss://llm-ege422gxipw24mlm.cn-beijing.maas.aliyuncs.com/api-ws/v1/realtime?model=qwen3.5-livetranslate-flash-realtime",
            realtimeWorkspace.CreateRealtimeEndpoint().AbsoluteUri);

        var textStandard = new AliyunTextTranslationOptions
        {
            ApiKey = "sk-test",
            Endpoint = standardIntlUrl,
            Model = "qwen-mt-flash"
        };
        Assert.Equal(
            "https://dashscope-intl.aliyuncs.com/compatible-mode/v1/chat/completions",
            textStandard.CreateEndpoint().AbsoluteUri);

        var summaryStandard = new AliyunVideoSummaryOptions
        {
            ApiKey = "sk-test",
            Endpoint = standardIntlUrl
        };
        Assert.Equal(
            "https://dashscope-intl.aliyuncs.com/api/v1/uploads?action=getPolicy&model=qwen3-asr-flash-filetrans",
            summaryStandard.CreateUploadPolicyEndpoint().AbsoluteUri);
        Assert.Equal(
            "https://dashscope-intl.aliyuncs.com/api/v1/services/audio/asr/transcription",
            summaryStandard.CreateTranscriptionEndpoint().AbsoluteUri);
        Assert.Equal(
            "https://dashscope-intl.aliyuncs.com/compatible-mode/v1/chat/completions",
            summaryStandard.CreateSummaryEndpoint().AbsoluteUri);
    }

    [Fact]
    public async Task StandardEndpointWithoutWorkspaceId_SanitizesErrorWithoutCrashing()
    {
        var options = new AliyunVideoSummaryOptions
        {
            ApiKey = "sk-secret-key-999",
            Endpoint = "https://dashscope.aliyuncs.com/compatible-mode/v1/chat/completions"
        };
        var tempFile = Path.Combine(Path.GetTempPath(), $"lingocaption-audio-{Guid.NewGuid():N}.m4a");
        await File.WriteAllBytesAsync(tempFile, [1, 2, 3, 4]);
        try
        {
            using var handler = new DelegateHandler((_, _) => Task.FromResult(
                new HttpResponseMessage(HttpStatusCode.Unauthorized)
                {
                    Content = new StringContent(
                        "invalid api key sk-secret-key-999",
                        Encoding.UTF8,
                        "application/json")
                }));
            using var client = new HttpClient(handler);
            var service = new AliyunBatchSpeechTranscriptionService(
                options,
                client,
                TimeSpan.FromMilliseconds(1));

            var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                service.TranscribeAsync(tempFile));

            Assert.DoesNotContain("sk-secret-key-999", error.Message, StringComparison.Ordinal);
            Assert.Contains("***", error.Message, StringComparison.Ordinal);
        }
        finally
        {
            if (File.Exists(tempFile))
            {
                File.Delete(tempFile);
            }
        }
    }

    private sealed class DelegateHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) => handler(request, cancellationToken);
    }
}
