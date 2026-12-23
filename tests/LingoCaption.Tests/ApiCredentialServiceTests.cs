using System.Text;
using LingoCaption.Models;
using LingoCaption.Services;

namespace LingoCaption.Tests;

public sealed class ApiCredentialServiceTests
{
    [Fact]
    public void SaveAndLoad_EncryptsWithDpapiAndRoundTrips()
    {
        var directory = CreateTestDirectory();
        try
        {
            var path = Path.Combine(directory, "credentials.dat");
            var service = new ApiCredentialService(path);
            const string apiKey = "sk-dpapi-secret-value-123456";
            const string endpoint =
                "https://llm-ege422gxipw24mlm.cn-beijing.maas.aliyuncs.com/compatible-mode/v1/chat/completions#";

            Assert.False(service.HasSavedCredentials);
            Assert.Equal(ApiCredentials.Empty, service.Load());

            service.Save(new ApiCredentials($"  {apiKey}  ", $"  {endpoint}  "));

            Assert.True(service.HasSavedCredentials);
            var rawBytes = File.ReadAllBytes(path);
            Assert.DoesNotContain(apiKey, Encoding.UTF8.GetString(rawBytes), StringComparison.Ordinal);
            Assert.DoesNotContain(apiKey, Encoding.Unicode.GetString(rawBytes), StringComparison.Ordinal);

            var loaded = service.Load();
            Assert.Equal(apiKey, loaded.ApiKey);
            Assert.Equal(endpoint, loaded.Endpoint);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void ClearAndEmptySave_RemoveCredentialFile()
    {
        var directory = CreateTestDirectory();
        try
        {
            var path = Path.Combine(directory, "credentials.dat");
            var service = new ApiCredentialService(path);

            service.Save(new ApiCredentials(
                "sk-clear-me",
                "https://dashscope.aliyuncs.com/compatible-mode/v1"));
            Assert.True(service.HasSavedCredentials);

            service.Clear();
            Assert.False(service.HasSavedCredentials);
            Assert.Equal(ApiCredentials.Empty, service.Load());

            service.Save(new ApiCredentials(
                "sk-clear-me-2",
                "https://dashscope.aliyuncs.com/compatible-mode/v1"));
            service.Save(ApiCredentials.Empty);
            Assert.False(service.HasSavedCredentials);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void Load_CorruptedFile_ThrowsFriendlyInvalidOperationException()
    {
        var directory = CreateTestDirectory();
        try
        {
            var path = Path.Combine(directory, "credentials.dat");
            File.WriteAllBytes(path, [1, 2, 3, 4, 5, 6, 7, 8]);
            var service = new ApiCredentialService(path);

            var error = Assert.Throws<InvalidOperationException>(() => service.Load());

            Assert.Contains("API 配置", error.Message, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static string CreateTestDirectory()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"LingoCaption-Test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        return directory;
    }
}
