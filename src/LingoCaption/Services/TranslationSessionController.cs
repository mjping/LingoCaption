using System.Runtime.ExceptionServices;
using LingoCaption.Audio;
using LingoCaption.Models;
using LingoCaption.Translation;

namespace LingoCaption.Services;

/// <summary>
/// 协调音频捕获与实时字幕的生命周期，并在意外断线时自动恢复当前会话。
/// </summary>
public sealed partial class TranslationSessionController : IAsyncDisposable
{
    private const int DefaultMaximumReconnectAttempts = 3;

    private readonly object _stateSync = new();
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private readonly IAudioCaptureService _capture;
    private readonly ISpeechTranslationService _translation;
    private readonly int _maximumReconnectAttempts;
    private readonly Func<int, TimeSpan> _reconnectDelayProvider;

    private TranslationSessionOptions? _sessionOptions;
    private CancellationTokenSource? _sessionCancellation;
    private Task? _reconnectTask;
    private bool _isRunning;
    private bool _isReconnecting;
    private bool _disposed;

    public TranslationSessionController(
        IAudioCaptureService capture,
        ISpeechTranslationService translation)
        : this(
            capture,
            translation,
            DefaultMaximumReconnectAttempts,
            attempt => TimeSpan.FromSeconds(Math.Pow(2, attempt - 1)))
    {
    }

    internal TranslationSessionController(
        IAudioCaptureService capture,
        ISpeechTranslationService translation,
        int maximumReconnectAttempts,
        Func<int, TimeSpan> reconnectDelayProvider)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumReconnectAttempts, 1);
        _capture = capture;
        _translation = translation;
        _maximumReconnectAttempts = maximumReconnectAttempts;
        _reconnectDelayProvider = reconnectDelayProvider;
        _capture.AudioAvailable += OnAudioAvailable;
        _capture.StatusChanged += ForwardStatus;
        _translation.StatusChanged += ForwardStatus;
        _translation.SubtitleUpdated += ForwardSubtitle;
        _translation.StatisticsUpdated += ForwardStatistics;
        _translation.SessionInterrupted += OnSessionInterrupted;
    }

    public event EventHandler<SubtitleUpdate>? SubtitleUpdated;
    public event EventHandler<string>? StatusChanged;
    public event EventHandler<TranslationSessionStatistics>? StatisticsUpdated;
    public event EventHandler<TranslationSessionStateChangedEventArgs>? SessionStateChanged;

    public bool IsRunning
    {
        get
        {
            lock (_stateSync)
            {
                return _isRunning;
            }
        }
    }

    public async Task StartAsync(
        TranslationSessionOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        await _lifecycleGate.WaitAsync(cancellationToken);
        try
        {
            lock (_stateSync)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_isRunning)
                {
                    return;
                }
            }

            var sessionCancellation = new CancellationTokenSource();
            lock (_stateSync)
            {
                _sessionOptions = options;
                _sessionCancellation = sessionCancellation;
                _isReconnecting = false;
            }

            using var startCancellation = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken,
                sessionCancellation.Token);
            try
            {
                // 先建立云端连接，再启动捕获，避免会话尚未就绪时丢失开头音频。
                StatusChanged?.Invoke(this, "正在连接字幕服务…");
                await _translation.StartAsync(options, startCancellation.Token);
                await _capture.StartAsync(startCancellation.Token);

                lock (_stateSync)
                {
                    _isRunning = true;
                }
                PublishSessionState(isRunning: true, isReconnecting: false);
                StatusChanged?.Invoke(this, "正在监听系统声音");
            }
            catch
            {
                sessionCancellation.Cancel();
                try
                {
                    await StopBackendsAsync();
                }
                finally
                {
                    ClearSessionState(sessionCancellation);
                }
                throw;
            }
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    public async Task StopAsync()
    {
        CancellationTokenSource? sessionCancellation;
        Task? reconnectTask;
        lock (_stateSync)
        {
            _isRunning = false;
            _isReconnecting = false;
            sessionCancellation = _sessionCancellation;
            reconnectTask = _reconnectTask;
        }

        // 先取消退避或正在进行的重连，再等待它退出，避免停止后又建立新连接。
        sessionCancellation?.Cancel();
        if (reconnectTask is not null)
        {
            try
            {
                await reconnectTask;
            }
            catch (OperationCanceledException)
            {
                // 用户停止导致的取消属于正常路径。
            }
        }

        await _lifecycleGate.WaitAsync();
        try
        {
            // 先阻止新音频进入，再让字幕服务结束会话并释放连接。
            try
            {
                await StopBackendsAsync();
            }
            finally
            {
                ClearSessionState(sessionCancellation);
                PublishSessionState(isRunning: false, isReconnecting: false);
                StatusChanged?.Invoke(this, "已停止");
            }
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    private async Task StopBackendsAsync()
    {
        Exception? captureError = null;
        try
        {
            await _capture.StopAsync();
        }
        catch (Exception ex)
        {
            captureError = ex;
        }

        try
        {
            await _translation.StopAsync();
        }
        catch (Exception translationError)
        {
            throw captureError is null
                ? translationError
                : new AggregateException(captureError, translationError);
        }

        if (captureError is not null)
        {
            ExceptionDispatchInfo.Capture(captureError).Throw();
        }
    }

    private void ClearSessionState(CancellationTokenSource? sessionCancellation)
    {
        CancellationTokenSource? cancellationToDispose = null;
        lock (_stateSync)
        {
            if (sessionCancellation is null
                || ReferenceEquals(_sessionCancellation, sessionCancellation))
            {
                cancellationToDispose = _sessionCancellation;
                _sessionCancellation = null;
                _sessionOptions = null;
                _reconnectTask = null;
                _isRunning = false;
                _isReconnecting = false;
            }
        }
        cancellationToDispose?.Dispose();
    }

    private void PublishSessionState(bool isRunning, bool isReconnecting)
    {
        SessionStateChanged?.Invoke(
            this,
            new TranslationSessionStateChangedEventArgs(isRunning, isReconnecting));
    }

    private void OnAudioAvailable(object? sender, AudioFrameEventArgs e)
    {
        _translation.PushAudio(e.Data);
    }

    private void ForwardStatus(object? sender, string status)
    {
        StatusChanged?.Invoke(this, status);
    }

    private void ForwardSubtitle(object? sender, SubtitleUpdate update)
    {
        SubtitleUpdated?.Invoke(this, update);
    }

    private void ForwardStatistics(object? sender, TranslationSessionStatistics statistics)
    {
        StatisticsUpdated?.Invoke(this, statistics);
    }

    public async ValueTask DisposeAsync()
    {
        lock (_stateSync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        _capture.AudioAvailable -= OnAudioAvailable;
        _capture.StatusChanged -= ForwardStatus;
        _translation.StatusChanged -= ForwardStatus;
        _translation.SubtitleUpdated -= ForwardSubtitle;
        _translation.StatisticsUpdated -= ForwardStatistics;
        _translation.SessionInterrupted -= OnSessionInterrupted;
        await StopAsync();
        await _capture.DisposeAsync();
        await _translation.DisposeAsync();
        _lifecycleGate.Dispose();
    }
}
