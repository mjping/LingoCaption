using System.IO.Pipes;
using System.Text.Json;
using System.Threading.Channels;
using LingoCaption.BrowserProtocol;

namespace LingoCaption.NativeHost;

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        // Read the exact extension allowlist written by the user-level registration script.
        try
        {
            using var manifest = JsonDocument.Parse(await File.ReadAllTextAsync(
                Path.Combine(AppContext.BaseDirectory, "com.lingocaption.browser.json")));
            var origins = manifest.RootElement.GetProperty("allowed_origins").EnumerateArray().Select(x => x.GetString());
            if (args.Length == 0 || !origins.Contains(args[0], StringComparer.Ordinal)) return 1;
        }
        catch { return 1; }

        using var cancellation = new CancellationTokenSource();
        var input = Console.OpenStandardInput();
        var output = Console.OpenStandardOutput();
        var snapshots = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(1)
        {
            SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.DropOldest
        });
        var reader = ReadBrowserAsync(input, snapshots.Writer, cancellation);
        try
        {
            await BrowserWire.WriteAsync(output, JsonSerializer.SerializeToUtf8Bytes(new
            {
                version = 1, type = "status", message = "桥接已启动，等待桌面开始会话"
            }), cancellation.Token);
            while (!cancellation.IsCancellationRequested)
            {
                await using var pipe = new NamedPipeClientStream(".", BrowserWire.PipeName, PipeDirection.InOut,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                try { await pipe.ConnectAsync(2000, cancellation.Token); }
                catch (TimeoutException) { continue; }
                using var connection = CancellationTokenSource.CreateLinkedTokenSource(cancellation.Token);
                var upload = CopySnapshotsAsync(pipe, snapshots.Reader, connection.Token);
                var download = CopyCommandsAsync(pipe, output, connection.Token);
                await Task.WhenAny(upload, download);
                await connection.CancelAsync();
                try { await Task.WhenAll(upload, download); }
                catch (Exception ex) when (ex is IOException or OperationCanceledException) { }
                // A closed desktop session requires an explicit new binding; no orphan host retries.
                break;
            }
            return 0;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or OperationCanceledException) { return 1; }
        finally
        {
            await cancellation.CancelAsync();
            input.Dispose();
            // Console input cancellation is not supported on all Windows runtimes. Observe completion
            // without preventing the native host process from exiting when the desktop disconnects.
            _ = reader.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
        }
    }

    private static async Task ReadBrowserAsync(Stream input, ChannelWriter<byte[]> writer, CancellationTokenSource cancellation)
    {
        try
        {
            while (await BrowserWire.ReadAsync(input, cancellation.Token) is { } payload)
            {
                var snapshot = JsonSerializer.Deserialize<BrowserSnapshot>(payload, BrowserWire.JsonOptions)
                    ?? throw new InvalidDataException();
                snapshot.Validate();
                await writer.WriteAsync(payload, cancellation.Token);
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or OperationCanceledException or ObjectDisposedException) { }
        finally { writer.TryComplete(); await cancellation.CancelAsync(); }
    }

    private static async Task CopySnapshotsAsync(Stream pipe, ChannelReader<byte[]> reader, CancellationToken cancellationToken)
    {
        await foreach (var payload in reader.ReadAllAsync(cancellationToken))
            await BrowserWire.WriteAsync(pipe, payload, cancellationToken);
    }

    private static async Task CopyCommandsAsync(Stream pipe, Stream output, CancellationToken cancellationToken)
    {
        while (await BrowserWire.ReadAsync(pipe, cancellationToken) is { } payload)
            await BrowserWire.WriteAsync(output, payload, cancellationToken);
    }
}
