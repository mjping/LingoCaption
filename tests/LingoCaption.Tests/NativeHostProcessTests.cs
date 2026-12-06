using System.Diagnostics;
using System.IO.Pipes;
using System.Text.Json;
using LingoCaption.BrowserProtocol;

namespace LingoCaption.Tests;

[Collection("Native host process")]
public sealed class NativeHostProcessTests
{
    [Fact]
    public async Task NativeHost_ValidatesOriginAndRelaysBothDirectionsWithoutConsoleNoise()
    {
        // Use the real executable, copied into a temporary deployment with a synthetic allowlist.
        var deployment = Path.Combine(Path.GetTempPath(), "LingoCaption-Host-Test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(deployment);
        foreach (var file in Directory.EnumerateFiles(Path.Combine(AppContext.BaseDirectory, "native-host")))
            File.Copy(file, Path.Combine(deployment, Path.GetFileName(file)));
        const string origin = "chrome-extension://aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa/";
        await File.WriteAllTextAsync(Path.Combine(deployment, "com.lingocaption.browser.json"),
            JsonSerializer.Serialize(new { allowed_origins = new[] { origin } }));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using (var rejected = Launch(deployment, "chrome-extension://bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb/"))
        {
            await rejected.WaitForExitAsync(deadline.Token); Assert.Equal(1, rejected.ExitCode);
            Assert.Empty(await rejected.StandardOutput.ReadToEndAsync(deadline.Token));
        }
        await using var pipe = new NamedPipeServerStream(BrowserWire.PipeName, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using var host = Launch(deployment, origin);
        try
        {
            var status = await BrowserWire.ReadAsync(host.StandardOutput.BaseStream, deadline.Token);
            using (var json = JsonDocument.Parse(status!)) Assert.Equal("status", json.RootElement.GetProperty("type").GetString());
            await pipe.WaitForConnectionAsync(deadline.Token);
            var configure = JsonSerializer.SerializeToUtf8Bytes(new BrowserCommand(1, "configure", "en", "zh"), BrowserWire.JsonOptions);
            await BrowserWire.WriteAsync(pipe, configure, deadline.Token);
            Assert.Equal(configure, await BrowserWire.ReadAsync(host.StandardOutput.BaseStream, deadline.Token));
            var snapshot = JsonSerializer.SerializeToUtf8Bytes(TestBrowserSource.Snapshot(0, new BrowserCue("a", 0, "你好", 0, 3)), BrowserWire.JsonOptions);
            await BrowserWire.WriteAsync(host.StandardInput.BaseStream, snapshot, deadline.Token);
            Assert.Equal(snapshot, await BrowserWire.ReadAsync(pipe, deadline.Token));
            var stop = JsonSerializer.SerializeToUtf8Bytes(new BrowserCommand(1, "stop"), BrowserWire.JsonOptions);
            await BrowserWire.WriteAsync(pipe, stop, deadline.Token);
            Assert.Equal(stop, await BrowserWire.ReadAsync(host.StandardOutput.BaseStream, deadline.Token));
            host.StandardInput.Close();
            await host.WaitForExitAsync(deadline.Token);
            Assert.Empty(await host.StandardError.ReadToEndAsync(deadline.Token));
        }
        finally
        {
            if (!host.HasExited) { host.Kill(entireProcessTree: true); await host.WaitForExitAsync(); }
            var resolved = Path.GetFullPath(deployment);
            Assert.StartsWith(Path.GetFullPath(Path.GetTempPath()), resolved, StringComparison.OrdinalIgnoreCase);
            Directory.Delete(resolved, recursive: true);
        }
    }

    private static Process Launch(string directory, string origin)
    {
        var start = new ProcessStartInfo(Path.Combine(directory, "LingoCaption.NativeHost.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        start.ArgumentList.Add(origin);
        return Process.Start(start)!;
    }
}
