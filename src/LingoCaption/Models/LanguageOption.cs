namespace LingoCaption.Models;

/// <summary>下拉列表显示名称与提供商语言代码的映射。</summary>
public sealed record LanguageOption(string DisplayName, string Code)
{
    public override string ToString() => DisplayName;
}
