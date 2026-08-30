namespace LingoCaption.Models;

/// <summary>表示字幕会话的可交互运行状态或自动重连状态发生变化。</summary>
public sealed class TranslationSessionStateChangedEventArgs(
    bool isRunning,
    bool isReconnecting) : EventArgs
{
    public bool IsRunning { get; } = isRunning;
    public bool IsReconnecting { get; } = isReconnecting;
}
