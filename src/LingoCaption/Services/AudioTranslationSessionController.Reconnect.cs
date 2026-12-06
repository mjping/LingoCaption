using LingoCaption.Models;
using LingoCaption.Translation;

namespace LingoCaption.Services;

internal sealed partial class AudioTranslationSessionController
{
    private void OnSessionInterrupted(
        object? sender,
        TranslationSessionInterruptedEventArgs args)
    {
        lock (_stateSync)
        {
            if (!_isRunning
                || _isReconnecting
                || _sessionOptions is null
                || _sessionCancellation is null
                || _sessionCancellation.IsCancellationRequested)
            {
                return;
            }

            _isReconnecting = true;
            _reconnectTask = ReconnectAsync(_sessionOptions, _sessionCancellation);
        }

        PublishSessionState(isRunning: true, isReconnecting: true);
        StatusChanged?.Invoke(this, $"{args.Message}，正在自动重连…");
    }

    private async Task ReconnectAsync(
        TranslationSessionOptions options,
        CancellationTokenSource sessionCancellation)
    {
        // 让中断事件先返回收包循环，StopAsync 才不会等待当前收包任务自身。
        await Task.Yield();
        var cancellationToken = sessionCancellation.Token;
        try
        {
            await _lifecycleGate.WaitAsync(cancellationToken);
            try
            {
                await StopBackendsAsync();
            }
            finally
            {
                _lifecycleGate.Release();
            }

            Exception? lastError = null;
            for (var attempt = 1; attempt <= _maximumReconnectAttempts; attempt++)
            {
                var delay = _reconnectDelayProvider(attempt);
                if (delay > TimeSpan.Zero)
                {
                    await Task.Delay(delay, cancellationToken);
                }

                StatusChanged?.Invoke(
                    this,
                    $"正在重新连接字幕服务（{attempt}/{_maximumReconnectAttempts}）…");

                await _lifecycleGate.WaitAsync(cancellationToken);
                try
                {
                    if (!IsCurrentSession(sessionCancellation))
                    {
                        return;
                    }

                    await _translation.StartAsync(options, cancellationToken);
                    try
                    {
                        ResetAudioTimeline();
                        await _capture.StartAsync(cancellationToken);
                    }
                    catch
                    {
                        await _translation.StopAsync();
                        throw;
                    }

                    lock (_stateSync)
                    {
                        if (!ReferenceEquals(_sessionCancellation, sessionCancellation))
                        {
                            return;
                        }

                        _isRunning = true;
                        _isReconnecting = false;
                        _reconnectTask = null;
                    }
                    PublishSessionState(isRunning: true, isReconnecting: false);
                    StatusChanged?.Invoke(this, "字幕服务已重新连接");
                    return;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    lastError = ex;
                    await StopBackendsAsync();
                }
                finally
                {
                    _lifecycleGate.Release();
                }
            }

            await StopAfterReconnectFailureAsync(sessionCancellation, lastError);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // StopAsync 会完成剩余清理和最终状态发布。
        }
        catch (Exception ex)
        {
            await StopAfterReconnectFailureAsync(sessionCancellation, ex);
        }
    }

    private async Task StopAfterReconnectFailureAsync(
        CancellationTokenSource sessionCancellation,
        Exception? lastError)
    {
        Exception? failure = lastError;
        await _lifecycleGate.WaitAsync();
        try
        {
            if (!IsCurrentSession(sessionCancellation))
            {
                return;
            }

            try
            {
                await StopBackendsAsync();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            lock (_stateSync)
            {
                _isRunning = false;
                _isReconnecting = false;
            }
            ClearSessionState(sessionCancellation);
        }
        finally
        {
            _lifecycleGate.Release();
        }

        PublishSessionState(isRunning: false, isReconnecting: false);
        var detail = failure is null ? string.Empty : $"：{failure.Message}";
        StatusChanged?.Invoke(this, $"自动重连失败，字幕会话已停止{detail}");
    }

    private bool IsCurrentSession(CancellationTokenSource sessionCancellation)
    {
        lock (_stateSync)
        {
            return ReferenceEquals(_sessionCancellation, sessionCancellation)
                && !sessionCancellation.IsCancellationRequested;
        }
    }

}
