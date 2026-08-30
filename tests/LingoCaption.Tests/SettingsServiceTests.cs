using LingoCaption.Models;
using LingoCaption.Services;

namespace LingoCaption.Tests;

public sealed class SettingsServiceTests
{
    [Fact]
    public void SaveAndLoad_PreservesSummaryOutputDirectory()
    {
        var directory = CreateTestDirectory();
        try
        {
            var settingsPath = Path.Combine(directory, "settings.json");
            var outputDirectory = Path.Combine(directory, "总结报告");
            var service = new SettingsService(settingsPath);

            service.Save(new AppSettings { SummaryOutputDirectory = outputDirectory });
            var loaded = service.Load();

            Assert.Equal(Path.GetFullPath(outputDirectory), loaded.SummaryOutputDirectory);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Load_LegacySettings_UsesDefaultSummaryOutputDirectory()
    {
        var directory = CreateTestDirectory();
        try
        {
            var settingsPath = Path.Combine(directory, "settings.json");
            await File.WriteAllTextAsync(settingsPath, "{\"Mode\":\"Caption\"}");

            var loaded = new SettingsService(settingsPath).Load();

            Assert.Equal(AppSettings.DefaultSummaryOutputDirectory, loaded.SummaryOutputDirectory);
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
