using System.IO.Pipes;
using System.Text.Json;
using LingoCaption.Browser;
using LingoCaption.BrowserProtocol;

namespace LingoCaption.Tests;

public sealed class NamedPipeBrowserSubtitleSourceTests
{
    [Fact]
    public async Task Protocol_HandshakeSequenceValidationReconnectAndStop()
    {
        var pipeName = "LingoCaption.Test." + Guid.NewGuid().ToString("N");
        await using var source = new NamedPipeBrowserSubtitleSource(pipeName);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        await source.StartAsync("en", "zh", timeout.Token);
        await using (var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly))
        {
            await client.ConnectAsync(timeout.Token);
            var command = JsonSerializer.Deserialize<BrowserCommand>((await BrowserWire.ReadAsync(client, timeout.Token))!, BrowserWire.JsonOptions)!;
            Assert.Equal("configure", command.Type); Assert.Equal("en", command.SourceLanguage);
            var snapshot = TestBrowserSource.Snapshot() with { Sequence = 10 };
            await BrowserWire.WriteAsync(client, JsonSerializer.SerializeToUtf8Bytes(snapshot, BrowserWire.JsonOptions), timeout.Token);
            await UntilAsync(() => source.Latest?.Sequence == 10, timeout.Token);
            await BrowserWire.WriteAsync(client, JsonSerializer.SerializeToUtf8Bytes(snapshot with { Sequence = 9 }, BrowserWire.JsonOptions), timeout.Token);
            await Task.Delay(50, timeout.Token); Assert.Equal(10, source.Latest!.Sequence);
            // A bad protocol frame terminates only this connection, not the listener.
            await BrowserWire.WriteAsync(client, JsonSerializer.SerializeToUtf8Bytes(snapshot with { Version = 99 }, BrowserWire.JsonOptions), timeout.Token);
            await UntilAsync(() => !source.IsConnected, timeout.Token);
        }
        await using var reconnected = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await reconnected.ConnectAsync(timeout.Token);
        await BrowserWire.ReadAsync(reconnected, timeout.Token);
        await BrowserWire.WriteAsync(reconnected, JsonSerializer.SerializeToUtf8Bytes(TestBrowserSource.Snapshot(), BrowserWire.JsonOptions), timeout.Token);
        await UntilAsync(() => source.Latest?.Sequence == 1, timeout.Token);
        var stop = source.StopAsync();
        var message = JsonSerializer.Deserialize<BrowserCommand>((await BrowserWire.ReadAsync(reconnected, timeout.Token))!, BrowserWire.JsonOptions)!;
        Assert.Equal("stop", message.Type); await stop;
        Assert.False(source.IsConnected); Assert.Null(source.Latest);
    }

    [Fact]
    public async Task StopWhileWaitingForBrowser_ReleasesPipeAndAllowsRestart()
    {
        await using var source = new NamedPipeBrowserSubtitleSource("LingoCaption.Test." + Guid.NewGuid().ToString("N"));
        await source.StartAsync("auto", "zh", default);
        await source.StopAsync().WaitAsync(TimeSpan.FromSeconds(2));
        await source.StartAsync("auto", "zh", default);
        await source.StopAsync().WaitAsync(TimeSpan.FromSeconds(2));
    }

    private static async Task UntilAsync(Func<bool> predicate, CancellationToken cancellationToken)
    {
        while (!predicate()) await Task.Delay(10, cancellationToken);
    }
}
