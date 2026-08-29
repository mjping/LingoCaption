namespace LingoCaption.Audio;

/// <summary>表示捕获后端产生的一帧 PCM 音频及其高精度时钟位置。</summary>
public sealed class AudioFrameEventArgs(byte[] data, long qpcPosition) : EventArgs
{
    /// <summary>独立拥有的音频数据，事件返回后仍可安全异步处理。</summary>
    public byte[] Data { get; } = data;

    /// <summary>捕获时由 Windows 提供的性能计数器位置。</summary>
    public long QpcPosition { get; } = qpcPosition;
}
