using System.IO;
using System.IO.Pipes;
using System.Text.Json;
using LingoCaption.BrowserProtocol;

namespace LingoCaption.Browser;

public sealed class NamedPipeBrowserSubtitleSource : IBrowserSubtitleSource
{
    private CancellationTokenSource? _cancellation;
    private Task? _listener;
    private NamedPipeServerStream? _pipe;
    private BrowserSnapshot? _latest;
    private volatile bool _connected;
    private string _diagnostic = "请在浏览器扩展中绑定视频";
    private readonly string _pipeName;

    public NamedPipeBrowserSubtitleSource() : this(BrowserWire.PipeName) { }
    internal NamedPipeBrowserSubtitleSource(string pipeName) => _pipeName = pipeName;

    public BrowserSnapshot? Latest => Volatile.Read(ref _latest);
    public bool IsConnected => _connected;
    public string Diagnostic => Volatile.Read(ref _diagnostic);

    public Task StartAsync(string sourceLanguage, string targetLanguage, CancellationToken cancellationToken)
    {
        if (_listener is not null) throw new InvalidOperationException("浏览器监听已经启动。");
        _latest = null;
        _cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _listener = ListenAsync(new BrowserCommand(BrowserWire.Version, "configure", sourceLanguage, targetLanguage), _cancellation.Token);
        return Task.CompletedTask;
    }

    private async Task ListenAsync(BrowserCommand command, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await using var pipe = new NamedPipeServerStream(_pipeName, PipeDirection.InOut, 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                _pipe = pipe;
                await pipe.WaitForConnectionAsync(cancellationToken);
                await BrowserWire.WriteAsync(pipe, JsonSerializer.SerializeToUtf8Bytes(command, BrowserWire.JsonOptions), cancellationToken);
                _diagnostic = "浏览器已连接";
                // Each connection starts a new sequence domain; do not revive the previous snapshot.
                Volatile.Write(ref _latest, null);
                _connected = true;
                while (await BrowserWire.ReadAsync(pipe, cancellationToken) is { } payload)
                {
                    var snapshot = JsonSerializer.Deserialize<BrowserSnapshot>(payload, BrowserWire.JsonOptions)
                        ?? throw new InvalidDataException();
                    snapshot.Validate();
                    var previous = Latest;
                    if (previous is not null && snapshot.Sequence <= previous.Sequence) continue;
                    Volatile.Write(ref _latest, snapshot);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { break; }
            catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or UnauthorizedAccessException)
            {
                _diagnostic = "浏览器连接中断或消息无效，请检查扩展及桥接注册";
            }
            finally
            {
                _connected = false;
                _pipe = null;
            }
            try { await Task.Delay(250, cancellationToken); }
            catch (OperationCanceledException) { break; }
        }
    }

    public async Task StopAsync()
    {
        if (_cancellation is null) return;
        try
        {
            if (_pipe is { IsConnected: true } pipe)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
                await BrowserWire.WriteAsync(pipe, JsonSerializer.SerializeToUtf8Bytes(
                    new BrowserCommand(BrowserWire.Version, "stop"), BrowserWire.JsonOptions), timeout.Token);
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException) { }
        try
        {
            await _cancellation.CancelAsync();
            if (_listener is not null) await _listener;
        }
        finally
        {
            _cancellation.Dispose();
            _cancellation = null;
            _listener = null;
            _latest = null;
        }
    }

    public async ValueTask DisposeAsync() => await StopAsync();
}
