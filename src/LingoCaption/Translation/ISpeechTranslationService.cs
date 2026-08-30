using LingoCaption.Models;

namespace LingoCaption.Translation;

/// <summary>
/// 定义流式语音字幕提供商。调用方推送 PCM，提供商异步发布翻译或识别字幕。
/// </summary>
public interface ISpeechTranslationService : IAsyncDisposable
{
    /// <summary>在提供商回调线程上发布局部或最终字幕。</summary>
    event EventHandler<SubtitleUpdate>? SubtitleUpdated;

    /// <summary>发布连接、会话或错误状态。</summary>
    event EventHandler<string>? StatusChanged;

    /// <summary>发布当前会话可直接观测的传输与响应指标快照。</summary>
    event EventHandler<TranslationSessionStatistics>? StatisticsUpdated;

    /// <summary>在非主动停止导致连接中断时发布一次通知。</summary>
    event EventHandler<TranslationSessionInterruptedEventArgs>? SessionInterrupted;

    bool IsRunning { get; }

    /// <summary>建立并初始化指定模式和语言的实时字幕会话。</summary>
    Task StartAsync(TranslationSessionOptions options, CancellationToken cancellationToken = default);

    /// <summary>非阻塞地提交一帧 16 kHz、16-bit、单声道 PCM 音频。</summary>
    void PushAudio(byte[] pcm16Audio);

    /// <summary>结束当前会话并释放相关网络资源。</summary>
    Task StopAsync();
}
