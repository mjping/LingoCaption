using LingoCaption.Audio;
using LingoCaption.Browser;
using LingoCaption.BrowserProtocol;
using LingoCaption.Models;
using LingoCaption.Translation;
using System.Threading.Channels;

namespace LingoCaption.Services;

/// <summary>Owns the selected browser source and the existing audio session; only one output path is active.</summary>
public sealed class TranslationSessionController : IAsyncDisposable
{
    private readonly AudioTranslationSessionController _audio;
    private readonly IBrowserSubtitleSource? _browser;
    private readonly ITextTranslationService? _text;
    private readonly TimeProvider _clock;
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private CancellationTokenSource? _cancellation;
    private Task? _run;
    private volatile bool _running;
    private volatile bool _usingBrowser;
    private volatile bool _browserMode;
    private volatile bool _acceptAudio;
    private bool _disposed;
    private long _outputVersion;
    private TimedSubtitleFrame? _currentFrame;
    private readonly Channel<TimedSubtitleFrame> _presentations = Channel.CreateBounded<TimedSubtitleFrame>(
        new BoundedChannelOptions(16) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });

    public TranslationSessionController(IAudioCaptureService capture, ISpeechTranslationService translation)
        : this(capture, translation, 3, attempt => TimeSpan.FromSeconds(Math.Pow(2, attempt - 1))) { }

    internal TranslationSessionController(IAudioCaptureService capture, ISpeechTranslationService translation,
        int maximumReconnectAttempts, Func<int, TimeSpan> reconnectDelayProvider)
    {
        _audio = new AudioTranslationSessionController(capture, translation, maximumReconnectAttempts, reconnectDelayProvider);
        _clock = TimeProvider.System;
        _audio.SubtitleUpdated += OnAudioSubtitle;
        _audio.StatusChanged += OnAudioStatus;
        _audio.StatisticsUpdated += OnAudioStatistics;
        _audio.SessionStateChanged += OnAudioState;
    }

    public TranslationSessionController(IAudioCaptureService capture, ISpeechTranslationService translation,
        IBrowserSubtitleSource browser, ITextTranslationService text)
        : this(capture, translation) { _browser = browser; _text = text; }

    internal TranslationSessionController(IAudioCaptureService capture, ISpeechTranslationService translation,
        IBrowserSubtitleSource browser, ITextTranslationService text, TimeProvider clock)
        : this(capture, translation, browser, text) { _clock = clock; }

    public event EventHandler<SubtitleUpdate>? SubtitleUpdated;
    public event EventHandler<TimedSubtitleFrame>? TimedSubtitleUpdated;
    public event EventHandler<string>? StatusChanged;
    public event EventHandler<TranslationSessionStatistics>? StatisticsUpdated;
    public event EventHandler<TranslationSessionStateChangedEventArgs>? SessionStateChanged;
    public event EventHandler<BrowserSessionDiagnostics>? BrowserDiagnosticsUpdated;
    public bool IsRunning => _browserMode ? _running : _audio.IsRunning;
    public bool UsingBrowser => _usingBrowser;
    public long OutputVersion => Interlocked.Read(ref _outputVersion);
    public bool IsCurrentFrame(TimedSubtitleFrame frame) => _running && _usingBrowser && _cancellation?.IsCancellationRequested == false
        && ReferenceEquals(Volatile.Read(ref _currentFrame), frame);

    public void AcknowledgePresentation(TimedSubtitleFrame frame)
    {
        if (IsCurrentFrame(frame)) _presentations.Writer.TryWrite(frame);
    }

    public async Task StartAsync(TranslationSessionOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        await _lifecycle.WaitAsync(cancellationToken);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (IsRunning) return;
            if (_run is not null) { await _run; _run = null; }
            _cancellation?.Dispose();
            _cancellation = null;
            _browserMode = _browser is not null && options.InputMode != SubtitleInputMode.SystemAudio;
            Interlocked.Increment(ref _outputVersion);
            if (!_browserMode)
            {
                _acceptAudio = true;
                await _audio.StartAsync(options, cancellationToken);
                return;
            }
            _cancellation = new CancellationTokenSource();
            while (_presentations.Reader.TryRead(out _)) { }
            _acceptAudio = false;
            try
            {
                using var registration = cancellationToken.Register(() => _cancellation.Cancel());
                cancellationToken.ThrowIfCancellationRequested();
                await _browser!.StartAsync(options.SourceLanguage, options.TargetLanguage ?? "zh", _cancellation.Token);
                cancellationToken.ThrowIfCancellationRequested();
            }
            catch
            {
                _cancellation.Cancel();
                try { await _browser!.StopAsync(); }
                finally { _cancellation.Dispose(); _cancellation = null; }
                throw;
            }
            _running = true;
            SessionStateChanged?.Invoke(this, new(true, false));
            StatusChanged?.Invoke(this, "正在探测浏览器字幕…");
            _run = RunBrowserAsync(options, _cancellation.Token);
        }
        finally { _lifecycle.Release(); }
    }

    private async Task RunBrowserAsync(TranslationSessionOptions options, CancellationToken cancellationToken)
    {
        await Task.Yield();
        await using var renderer = new BrowserSubtitleTranslator(_text!, options, _clock);
        var started = _clock.GetTimestamp();
        var lastMessage = started;
        long? unavailableSince = null;
        long? readySince = null;
        long? lastSwitch = null;
        BrowserSnapshot? previous = null;
        var hasBrowser = false;
        var audioStarted = false;
        string reason = "请在扩展中绑定视频";
        long lastDiagnostic = started;
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var now = _clock.GetTimestamp();
                while (_presentations.Reader.TryRead(out var presented)) renderer.AcknowledgePresentation(presented);
                var snapshot = _browser!.Latest;
                if (snapshot is not null && !ReferenceEquals(snapshot, previous))
                {
                    lastMessage = now;
                    if (snapshot.Ended) { reason = "绑定视频已关闭或播放结束"; break; }
                    previous = snapshot;
                    renderer.Update(snapshot);
                }
                var healthy = _browser.IsConnected && snapshot is { Available: true }
                    && _clock.GetElapsedTime(lastMessage, now).TotalSeconds < 5;
                if (healthy)
                {
                    unavailableSince = null;
                    readySince ??= now;
                    var cooled = lastSwitch is null || _clock.GetElapsedTime(lastSwitch.Value, now).TotalSeconds >= 10;
                    if (!_usingBrowser && (!audioStarted || (cooled && _clock.GetElapsedTime(readySince.Value, now).TotalSeconds >= 1)))
                    {
                        _acceptAudio = false;
                        Interlocked.Increment(ref _outputVersion);
                        await _audio.StopAsync();
                        audioStarted = false;
                        _usingBrowser = true;
                        hasBrowser = true;
                        lastSwitch = now;
                        reason = "已优先使用浏览器字幕";
                        StatusChanged?.Invoke(this, reason);
                        StatisticsUpdated?.Invoke(this, TranslationSessionStatistics.Empty);
                    }
                }
                else
                {
                    renderer.Suspend();
                    readySince = null;
                    // A known track without active cues remains Available: silence is not a source failure.
                    unavailableSince ??= !_browser.IsConnected || _clock.GetElapsedTime(lastMessage, now).TotalSeconds >= 5
                        ? lastMessage : now;
                    var timeout = hasBrowser ? 5 : 3;
                    var elapsed = _clock.GetElapsedTime(hasBrowser ? unavailableSince.Value : started, now).TotalSeconds;
                    if (elapsed >= timeout && options.InputMode == SubtitleInputMode.Auto && !audioStarted)
                    {
                        _usingBrowser = false;
                        _currentFrame = null;
                        Interlocked.Increment(ref _outputVersion);
                        reason = "字幕不可用，已回退系统音频（包含其他应用声音）";
                        StatusChanged?.Invoke(this, reason);
                        _acceptAudio = true;
                        await _audio.StartAsync(options, cancellationToken);
                        audioStarted = true;
                        lastSwitch = now;
                    }
                    if (elapsed >= timeout && options.InputMode == SubtitleInputMode.BrowserOnly)
                    {
                        if (_usingBrowser) Interlocked.Increment(ref _outputVersion);
                        _usingBrowser = false;
                        _currentFrame = null;
                        reason = "浏览器字幕不可用；仅浏览器模式不会捕获系统声音";
                    }
                    if (_usingBrowser)
                    {
                        var empty = new TimedSubtitleFrame(0, "", "", "", "", 0, 0, 1, true);
                        _currentFrame = empty;
                        TimedSubtitleUpdated?.Invoke(this, empty);
                    }
                }

                if (_usingBrowser && healthy)
                {
                    var frame = renderer.Tick();
                    Volatile.Write(ref _currentFrame, frame);
                    TimedSubtitleUpdated?.Invoke(this, frame);
                }
                if (audioStarted && !_audio.IsRunning)
                {
                    reason = "语音服务重连失败，会话已停止";
                    break;
                }
                if (_clock.GetElapsedTime(lastDiagnostic, now).TotalMilliseconds >= 250)
                {
                    lastDiagnostic = now;
                    BrowserDiagnosticsUpdated?.Invoke(this, new(_usingBrowser, _usingBrowser ? snapshot?.Source ?? ""
                        : audioStarted ? "系统音频" : "等待浏览器",
                        snapshot?.Title ?? "未绑定视频", snapshot?.TrackLabel ?? "未选择字幕轨",
                        renderer.Error ?? (_currentFrame is { IsTranslated: false } ? "正在翻译，暂时显示原文"
                            : snapshot is null ? _browser.Diagnostic : reason), renderer.Requests,
                        renderer.CacheHits, renderer.Displayed, renderer.OnTime, renderer.FirstTranslationMilliseconds));
                }
                await Task.Delay(TimeSpan.FromMilliseconds(50), _clock, cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { reason = "已停止"; }
        catch (UnauthorizedAccessException) { reason = "文本翻译鉴权失败，请检查百炼凭据及模型权限"; }
        catch (Exception) { reason = "字幕会话失败，请检查浏览器连接及服务配置"; }
        finally
        {
            _usingBrowser = false;
            _acceptAudio = false;
            _currentFrame = null;
            Interlocked.Increment(ref _outputVersion);
            try { await _audio.StopAsync(); }
            catch { reason = "音频资源关闭失败，请重启应用"; }
            finally
            {
                try { await _browser!.StopAsync(); }
                finally
                {
                    _running = false;
                    SessionStateChanged?.Invoke(this, new(false, false));
                    StatusChanged?.Invoke(this, reason);
                }
            }
        }
    }

    public async Task StopAsync()
    {
        _acceptAudio = false;
        _cancellation?.Cancel();
        await _lifecycle.WaitAsync();
        try
        {
            // Start may have created its cancellation source while Stop was waiting for the lifecycle gate.
            _cancellation?.Cancel();
            if (_run is not null) await _run;
            else await _audio.StopAsync();
        }
        finally
        {
            _run = null;
            _cancellation?.Dispose();
            _cancellation = null;
            _running = false;
            _usingBrowser = false;
            Interlocked.Increment(ref _outputVersion);
            _lifecycle.Release();
        }
    }

    private void OnAudioSubtitle(object? sender, SubtitleUpdate update)
    {
        if (_acceptAudio) SubtitleUpdated?.Invoke(this, update);
    }
    private void OnAudioStatus(object? sender, string status)
    {
        if (_acceptAudio) StatusChanged?.Invoke(this, status);
    }
    private void OnAudioStatistics(object? sender, TranslationSessionStatistics statistics)
    {
        if (_acceptAudio) StatisticsUpdated?.Invoke(this, statistics);
    }
    private void OnAudioState(object? sender, TranslationSessionStateChangedEventArgs state)
    {
        if (!_browserMode) SessionStateChanged?.Invoke(this, state);
    }

    internal static int CalculateMissingAudioByteCount(long previousFrameEndQpc, long currentFrameStartQpc)
        => AudioTranslationSessionController.CalculateMissingAudioByteCount(previousFrameEndQpc, currentFrameStartQpc);

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        try { await StopAsync(); }
        finally
        {
            _audio.SubtitleUpdated -= OnAudioSubtitle;
            _audio.StatusChanged -= OnAudioStatus;
            _audio.StatisticsUpdated -= OnAudioStatistics;
            _audio.SessionStateChanged -= OnAudioState;
            try { await _audio.DisposeAsync(); }
            finally
            {
                try { if (_browser is not null) await _browser.DisposeAsync(); }
                finally
                {
                    try { if (_text is not null) await _text.DisposeAsync(); }
                    finally { _lifecycle.Dispose(); }
                }
            }
        }
    }
}
