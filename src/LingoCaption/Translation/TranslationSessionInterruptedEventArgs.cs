namespace LingoCaption.Translation;

/// <summary>表示实时字幕连接在未主动停止时意外中断。</summary>
public sealed class TranslationSessionInterruptedEventArgs(string message) : EventArgs
{
    public string Message { get; } = message;
}
