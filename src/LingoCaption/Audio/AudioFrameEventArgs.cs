namespace LingoCaption.Audio;

public sealed class AudioFrameEventArgs(byte[] data, long qpcPosition) : EventArgs
{
    public byte[] Data { get; } = data;
    public long QpcPosition { get; } = qpcPosition;
}
