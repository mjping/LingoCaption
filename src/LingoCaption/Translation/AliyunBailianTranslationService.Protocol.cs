using System.Net.WebSockets;
using System.Text.Json;
using System.Threading.Channels;
using LingoCaption.Models;

namespace LingoCaption.Translation;

public sealed partial class AliyunBailianTranslationService
{
    private static void ValidateSessionOptions(TranslationSessionOptions options)
    {
        if (!Enum.IsDefined(options.Mode))
        {
            throw new ArgumentException("实时字幕模式无效。", nameof(options));
        }

        if (string.IsNullOrWhiteSpace(options.SourceLanguage))
        {
            throw new ArgumentException("请选择音频语言。", nameof(options));
        }

        if (options.Mode == TranslationSessionOptions.SessionMode.Translation
            && string.IsNullOrWhiteSpace(options.TargetLanguage))
        {
            throw new ArgumentException("请选择目标语言。", nameof(options));
        }

        if (!Enum.IsDefined(options.VoiceActivityDetectionPreset))
        {
            throw new ArgumentException("断句速度设置无效。", nameof(options));
        }
    }

    private static object CreateSessionUpdate(TranslationSessionOptions options)
    {
        var inputAudioTranscription = new Dictionary<string, object?>();
        if (options.Mode == TranslationSessionOptions.SessionMode.Translation)
        {
            // LiveTranslate 默认开启 ASR；显式 null 才能在协议层停止原文输出。
            // 单语自动检测需要首个完整识别事件中的 language，锁定后再按用户设置恢复。
            inputAudioTranscription["model"] = options.RequestSourceText
                || options.ShouldLockDetectedSourceLanguage
                ? AsrRealtimeModel
                : null;
        }

        if (!options.UsesAutomaticSourceLanguage)
        {
            inputAudioTranscription["language"] = options.SourceLanguage;
        }

        var turnDetection = new
        {
            type = "server_vad",
            threshold = 0.2,
            silence_duration_ms = GetVadSilenceDurationMilliseconds(options)
        };

        // 捕获格式、ASR 输入格式和采样率必须同步修改，否则会导致识别速度或音高异常。
        if (options.Mode == TranslationSessionOptions.SessionMode.Caption)
        {
            // Qwen ASR-only 通过端点查询参数选模型，会话中不发送 translation 配置。
            return new
            {
                event_id = CreateEventId(),
                type = "session.update",
                session = new
                {
                    sample_rate = 16_000,
                    input_audio_format = "pcm",
                    input_audio_transcription = inputAudioTranscription,
                    turn_detection = turnDetection
                }
            };
        }

        return new
        {
            event_id = CreateEventId(),
            type = "session.update",
            session = new
            {
                modalities = new[] { "text" },
                sample_rate = 16_000,
                input_audio_format = "pcm",
                input_audio_transcription = inputAudioTranscription,
                turn_detection = turnDetection,
                translation = new
                {
                    language = options.TargetLanguage
                }
            }
        };
    }

    private static object CreateSourceLanguageLockUpdate(
        TranslationSessionOptions.SessionMode mode,
        string language,
        bool requestSourceText)
    {
        var inputAudioTranscription = new Dictionary<string, object?>
        {
            ["language"] = language
        };
        if (mode == TranslationSessionOptions.SessionMode.Translation)
        {
            // 首段检测完成后，关闭为检测而临时启用的 ASR，避免后续原文输出与用量。
            inputAudioTranscription["model"] = requestSourceText
                ? AsrRealtimeModel
                : null;
        }

        return new
        {
            event_id = CreateEventId(),
            type = "session.update",
            session = new
            {
                input_audio_transcription = inputAudioTranscription
            }
        };
    }

    private static int GetVadSilenceDurationMilliseconds(TranslationSessionOptions options)
    {
        return (options.Mode, options.VoiceActivityDetectionPreset) switch
        {
            (TranslationSessionOptions.SessionMode.Translation,
                TranslationSessionOptions.VadPreset.Fast) => 600,
            (TranslationSessionOptions.SessionMode.Translation,
                TranslationSessionOptions.VadPreset.Balanced) => 1_000,
            (TranslationSessionOptions.SessionMode.Translation,
                TranslationSessionOptions.VadPreset.Accurate) => 1_500,
            (TranslationSessionOptions.SessionMode.Caption,
                TranslationSessionOptions.VadPreset.Fast) => 300,
            (TranslationSessionOptions.SessionMode.Caption,
                TranslationSessionOptions.VadPreset.Balanced) => 450,
            (TranslationSessionOptions.SessionMode.Caption,
                TranslationSessionOptions.VadPreset.Accurate) => 800,
            _ => throw new ArgumentOutOfRangeException(
                nameof(options),
                "断句速度设置无效。")
        };
    }

    private static long CalculateSilentTailBudgetBytes(int vadSilenceDurationMilliseconds)
    {
        return (long)PcmBytesPerSecond
            * (vadSilenceDurationMilliseconds + SilentTailSafetyMarginMilliseconds)
            / 1_000;
    }

    private static bool IsPcmSilence(ReadOnlySpan<byte> pcm16Audio)
    {
        foreach (var value in pcm16Audio)
        {
            if (value != 0)
            {
                return false;
            }
        }

        return true;
    }

    private async Task SendAudioLoopAsync(
        IRealtimeWebSocketConnection socket,
        ChannelReader<byte[]> audioReader,
        CancellationToken cancellationToken)
    {
        // 阿里云实时协议通过 JSON 文本消息承载 Base64 编码的 PCM 帧。
        await foreach (var audio in audioReader.ReadAllAsync(cancellationToken))
        {
            await SendJsonAsync(
                socket,
                new
                {
                    event_id = CreateEventId(),
                    type = "input_audio_buffer.append",
                    audio = Convert.ToBase64String(audio)
                },
                cancellationToken);
        }
    }

    private async Task ReceiveLoopAsync(
        IRealtimeWebSocketConnection socket,
        TaskCompletionSource<bool> sessionUpdated,
        TaskCompletionSource<bool> sessionFinished,
        CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested
                   && socket.State is WebSocketState.Open or WebSocketState.CloseSent)
            {
                var message = await socket.ReceiveAsync(cancellationToken);
                if (message.MessageType == WebSocketMessageType.Close)
                {
                    var closeMessage = CreateRemoteCloseMessage(message);
                    sessionUpdated.TrySetException(new InvalidOperationException(closeMessage));
                    sessionFinished.TrySetResult(true);
                    ReportUnexpectedInterruption(closeMessage);
                    return;
                }

                if (message.MessageType == WebSocketMessageType.Text)
                {
                    HandleServerEvent(
                        message.Payload,
                        sessionUpdated,
                        sessionFinished);
                }
            }

            if (!cancellationToken.IsCancellationRequested)
            {
                ReportUnexpectedInterruption("阿里云百炼连接已中断");
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            sessionUpdated.TrySetCanceled(cancellationToken);
        }
        catch (Exception ex)
        {
            sessionUpdated.TrySetException(ex);
            sessionFinished.TrySetException(ex);
            ReportUnexpectedInterruption("阿里云百炼连接已中断");
        }
    }

    private string CreateRemoteCloseMessage(RealtimeWebSocketMessage message)
    {
        var detail = SanitizeProviderMessage(message.CloseStatusDescription ?? string.Empty);
        if (detail.Contains("system capacity limits", StringComparison.OrdinalIgnoreCase))
        {
            return "阿里云百炼当前请求受限：服务容量暂时不足，请稍后重试。";
        }

        if (!string.IsNullOrWhiteSpace(detail))
        {
            return $"阿里云百炼连接已被远端关闭：{detail}";
        }

        return message.CloseStatus is WebSocketCloseStatus closeStatus
            ? $"阿里云百炼连接已被远端关闭（{(int)closeStatus}）。"
            : "阿里云百炼连接已被远端关闭。";
    }

    private void ReportUnexpectedInterruption(string message)
    {
        lock (_stateSync)
        {
            // 主动停止会先把运行标志清零；此时收到关闭帧不应触发自动重连。
            if (!_isRunning)
            {
                return;
            }

            _isRunning = false;
        }

        lock (_statisticsSync)
        {
            _providerErrorCount++;
        }
        FinalizePendingSegments();
        PublishStatistics();
        StatusChanged?.Invoke(this, message);
        SessionInterrupted?.Invoke(this, new TranslationSessionInterruptedEventArgs(message));
    }

    private void HandleServerEvent(
        ReadOnlyMemory<byte> json,
        TaskCompletionSource<bool> sessionUpdated,
        TaskCompletionSource<bool> sessionFinished)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (!root.TryGetProperty("type", out var typeElement))
        {
            return;
        }

        switch (typeElement.GetString())
        {
            case "session.updated":
                if (!sessionUpdated.TrySetResult(true))
                {
                    TaskCompletionSource<bool>? sourceLanguageLockUpdated;
                    lock (_stateSync)
                    {
                        sourceLanguageLockUpdated = _sourceLanguageLockUpdated;
                    }

                    sourceLanguageLockUpdated?.TrySetResult(true);
                }
                break;

            case "session.finished":
                FinalizePendingSegments();
                sessionFinished.TrySetResult(true);
                break;

            case "input_audio_buffer.speech_started":
                BeginSubtitleSegment(root);
                break;

            case "input_audio_buffer.speech_stopped":
                MarkSubtitleSegmentStopped(root);
                break;

            case "conversation.item.created":
                RegisterConversationItem(root);
                break;

            case "conversation.item.input_audio_transcription.text":
                var partialTranscriptionSegment = GetInputSubtitleSegment(root);
                if (partialTranscriptionSegment is null)
                {
                    break;
                }

                // 官方协议要求实时预览拼接已确认前缀与待确认尾部；最终事件会再覆盖完整结果。
                var transcriptionPreview = ReadPreviewText(
                    root,
                    out var stableTranscriptionLength);
                if (_sessionMode == TranslationSessionOptions.SessionMode.Caption)
                {
                    partialTranscriptionSegment.PrimaryText = transcriptionPreview;
                    partialTranscriptionSegment.PrimaryStableTextLength =
                        stableTranscriptionLength;
                    partialTranscriptionSegment.PrimaryPredictedStableTextLength =
                        partialTranscriptionSegment.PrimaryHypothesisStabilizer.Observe(
                            transcriptionPreview,
                            stableTranscriptionLength);
                    partialTranscriptionSegment.PrimaryIsFinal = false;
                    RecordFirstResultLatency(partialTranscriptionSegment, transcriptionPreview);
                    PublishSubtitle(partialTranscriptionSegment);
                }
                else if (_requestSourceText)
                {
                    partialTranscriptionSegment.SecondaryText = transcriptionPreview;
                    partialTranscriptionSegment.SecondaryStableTextLength =
                        stableTranscriptionLength;
                    partialTranscriptionSegment.SecondaryPredictedStableTextLength =
                        partialTranscriptionSegment.SecondaryHypothesisStabilizer.Observe(
                            transcriptionPreview,
                            stableTranscriptionLength);
                    partialTranscriptionSegment.SecondaryIsFinal = false;
                    PublishSubtitle(partialTranscriptionSegment);
                }
                break;

            case "conversation.item.input_audio_transcription.completed":
                var completedTranscription = ReadString(root, "transcript");
                TryLockDetectedSourceLanguage(root, completedTranscription);

                var completedTranscriptionSegment = GetInputSubtitleSegment(root);
                if (completedTranscriptionSegment is null)
                {
                    break;
                }

                if (_sessionMode == TranslationSessionOptions.SessionMode.Caption)
                {
                    completedTranscriptionSegment.PrimaryText = completedTranscription;
                    completedTranscriptionSegment.PrimaryStableTextLength =
                        completedTranscription.Length;
                    completedTranscriptionSegment.PrimaryPredictedStableTextLength =
                        completedTranscription.Length;
                    completedTranscriptionSegment.PrimaryHypothesisStabilizer.Reset();
                    completedTranscriptionSegment.PrimaryIsFinal = true;
                    RecordFirstResultLatency(completedTranscriptionSegment, completedTranscription);
                    RecordFinalResultLatency(completedTranscriptionSegment);
                    SetSegmentOutcome(
                        completedTranscriptionSegment,
                        string.IsNullOrWhiteSpace(completedTranscription)
                            ? SegmentOutcome.Failed
                            : SegmentOutcome.Completed);
                    PublishSubtitle(completedTranscriptionSegment);
                }
                else if (_requestSourceText)
                {
                    completedTranscriptionSegment.SecondaryText = completedTranscription;
                    completedTranscriptionSegment.SecondaryStableTextLength =
                        completedTranscription.Length;
                    completedTranscriptionSegment.SecondaryPredictedStableTextLength =
                        completedTranscription.Length;
                    completedTranscriptionSegment.SecondaryHypothesisStabilizer.Reset();
                    completedTranscriptionSegment.SecondaryIsFinal = true;
                    PublishSubtitle(completedTranscriptionSegment);
                }
                break;

            case "response.text.text":
                if (_sessionMode != TranslationSessionOptions.SessionMode.Translation)
                {
                    break;
                }

                var partialTranslationSegment = GetTranslationSubtitleSegment(root);
                if (partialTranslationSegment is null)
                {
                    break;
                }

                partialTranslationSegment.PrimaryText = ReadPreviewText(
                    root,
                    out var stableTranslationLength);
                partialTranslationSegment.PrimaryStableTextLength = stableTranslationLength;
                partialTranslationSegment.PrimaryPredictedStableTextLength =
                    partialTranslationSegment.PrimaryHypothesisStabilizer.Observe(
                        partialTranslationSegment.PrimaryText,
                        stableTranslationLength);
                partialTranslationSegment.PrimaryIsFinal = false;
                RegisterResponseSegment(root, partialTranslationSegment);
                RecordFirstResultLatency(
                    partialTranslationSegment,
                    partialTranslationSegment.PrimaryText);
                PublishSubtitle(partialTranslationSegment);
                break;

            case "response.text.done":
                if (_sessionMode != TranslationSessionOptions.SessionMode.Translation)
                {
                    break;
                }

                var completedTranslationSegment = GetTranslationSubtitleSegment(root);
                if (completedTranslationSegment is null)
                {
                    break;
                }

                completedTranslationSegment.PrimaryText = ReadString(root, "text");
                completedTranslationSegment.PrimaryStableTextLength =
                    completedTranslationSegment.PrimaryText.Length;
                completedTranslationSegment.PrimaryPredictedStableTextLength =
                    completedTranslationSegment.PrimaryText.Length;
                completedTranslationSegment.PrimaryHypothesisStabilizer.Reset();
                completedTranslationSegment.PrimaryIsFinal = true;
                RegisterResponseSegment(root, completedTranslationSegment);
                RecordFirstResultLatency(
                    completedTranslationSegment,
                    completedTranslationSegment.PrimaryText);
                RecordFinalResultLatency(completedTranslationSegment);
                PublishSubtitle(completedTranslationSegment);
                break;

            case "response.done":
                HandleResponseDone(root);
                break;

            case "conversation.item.input_audio_transcription.failed":
                HandleTranscriptionFailure(root);
                StatusChanged?.Invoke(this, "当前语音片段识别失败");
                break;

            case "error":
                var message = root.TryGetProperty("error", out var error)
                    ? ReadString(error, "message")
                    : string.Empty;
                message = SanitizeProviderMessage(message);
                var exception = new InvalidOperationException(
                    string.IsNullOrWhiteSpace(message)
                        ? "阿里云百炼返回未知错误。"
                        : $"阿里云百炼请求失败：{message}");
                lock (_statisticsSync)
                {
                    _providerErrorCount++;
                }
                PublishStatistics();
                if (!sessionUpdated.TrySetException(exception))
                {
                    TaskCompletionSource<bool>? sourceLanguageLockUpdated;
                    lock (_stateSync)
                    {
                        sourceLanguageLockUpdated = _sourceLanguageLockUpdated;
                    }

                    sourceLanguageLockUpdated?.TrySetException(exception);
                }
                StatusChanged?.Invoke(this, exception.Message);
                break;
        }
    }

    private static string ReadString(JsonElement element, string propertyName)
    {
        return element.TryGetProperty(propertyName, out var value)
            ? value.GetString() ?? string.Empty
            : string.Empty;
    }

    private static string ReadPreviewText(
        JsonElement element,
        out int stableTextLength)
    {
        var stableText = ReadString(element, "text");
        stableTextLength = stableText.Length;
        return string.Concat(stableText, ReadString(element, "stash"));
    }

    private async Task SendJsonAsync(
        IRealtimeWebSocketConnection socket,
        object payload,
        CancellationToken cancellationToken)
    {
        await _sendGate.WaitAsync(cancellationToken);
        try
        {
            var json = JsonSerializer.SerializeToUtf8Bytes(payload);
            await socket.SendTextAsync(json, cancellationToken);
        }
        finally
        {
            _sendGate.Release();
        }
    }

    private static string CreateEventId()
    {
        return $"event_{Guid.NewGuid():N}";
    }

}
