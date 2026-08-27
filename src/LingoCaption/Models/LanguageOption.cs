namespace LingoCaption.Models;

public sealed record LanguageOption(string DisplayName, string Code)
{
    public override string ToString() => DisplayName;
}
