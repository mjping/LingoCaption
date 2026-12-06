namespace LingoCaption.BrowserProtocol;

public sealed record BrowserCue(string Id, int Revision, string Text, double Start, double End);
