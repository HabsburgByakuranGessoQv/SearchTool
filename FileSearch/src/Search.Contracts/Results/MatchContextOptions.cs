using System.Text.Json.Serialization;

namespace Search.Contracts;

/// <summary>Display-only line context frozen with a new search. Null on older jobs means legacy display.</summary>
public sealed record MatchContextOptions([property: JsonRequired] int BeforeLines, [property: JsonRequired] int AfterLines)
{
    public bool Enabled { get; init; } = true;
    public const int MaximumLines = 100;
    public static MatchContextOptions Copy(MatchContextOptions value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.BeforeLines is < 0 or > MaximumLines || value.AfterLines is < 0 or > MaximumLines)
            throw new ArgumentException("前后文行数必须在 0 到 100 之间。", nameof(value));
        return value with { };
    }
}
