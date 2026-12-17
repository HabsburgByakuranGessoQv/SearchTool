namespace Search.Contracts;

public enum NameConditionType { Contains, StartsWith, EndsWith, Equals, Pattern, NoExtension, All, Any, Not, WordList }
public enum NamePartType { Text, AnyText, OneCharacter, LegacyCharacter, LegacyWordStart, LegacyWordEnd }

public sealed record NamePart
{
    public NamePartType Type { get; init; }
    public string Text { get; init; } = "";
}

public sealed record NameCondition
{
    public const int MaximumNodes = 768;
    public const int MaximumParts = 384;
    public NameConditionType Type { get; init; }
    public string Text { get; init; } = "";
    public NamePart[] Parts { get; init; } = [];
    public NameCondition[] Children { get; init; } = [];
    public bool FromStart { get; init; }
    public bool ToEnd { get; init; }
    public bool WholeWords { get; init; }
    public WordListReference? WordList { get; init; }
    public WordListSnapshot? WordListSource { get; init; }
}
