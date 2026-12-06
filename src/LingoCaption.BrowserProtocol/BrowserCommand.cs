namespace LingoCaption.BrowserProtocol;

public sealed record BrowserCommand(int Version, string Type, string SourceLanguage = "auto", string TargetLanguage = "zh");
