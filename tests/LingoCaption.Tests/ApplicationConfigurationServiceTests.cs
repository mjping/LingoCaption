using LingoCaption.Services;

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
}
