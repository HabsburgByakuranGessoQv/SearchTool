using System.Text.Json.Serialization;

namespace Search.Contracts;

public enum FuzzyMatchLevel { VerySimilar, Similar, Approximate }

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record FuzzyTextCondition
{
    public string Text { get; init; } = "";
    public FuzzyMatchLevel Level { get; init; } = FuzzyMatchLevel.Similar;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? LegacyLikeProfile { get; init; }
}

/// <summary>Validates original text without trimming, folding or Unicode normalization.</summary>
public static class FuzzyTextContract
{
    public static FuzzyTextCondition Copy(FuzzyTextCondition value)
    {
        _ = ScalarCount(value);
        return value with { };
    }

    public static int EffectiveEdits(FuzzyTextCondition value)
    {
        var length = ScalarCount(value);
        if (value.LegacyLikeProfile is { } profile)
            return Math.Min(value.Text.Length, 1 + value.Text.Length / (profile switch { 0 => 8, 1 => 6, 2 => 4, _ => throw Invalid(value) }));
        var edits = value.Level switch
        {
            FuzzyMatchLevel.VerySimilar => length / 8,
            FuzzyMatchLevel.Similar => length / 4,
            FuzzyMatchLevel.Approximate => Math.Max(1, length / 3),
            _ => throw Invalid(value)
        };
        return Math.Min(length - 1, Math.Min(3, edits));
    }

    public static int ScalarCount(FuzzyTextCondition value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (!Enum.IsDefined(value.Level) || string.IsNullOrWhiteSpace(value.Text) || value.Text.Contains('\0')) throw Invalid(value);
        if (value.LegacyLikeProfile is { } profile && (profile is < 0 or > 2 || value.Text.Length > 4096 || value.Text.Any(character => character is '\r' or '\n'))) throw Invalid(value);
        var count = 0;
        for (var index = 0; index < value.Text.Length; index++)
        {
            var character = value.Text[index];
            if (char.IsHighSurrogate(character))
            {
                if (index + 1 >= value.Text.Length || !char.IsLowSurrogate(value.Text[index + 1])) throw Invalid(value);
                index++;
            }
            else if (char.IsLowSurrogate(character)) throw Invalid(value);
            if (++count > (value.LegacyLikeProfile is null ? 128 : 4096)) throw Invalid(value);
        }
        return count;
    }

    private static ArgumentException Invalid(FuzzyTextCondition value) => value.LegacyLikeProfile is null
        ? new("近似文字应为1至128个有效字符，不能仅含空白或包含空字符；请使用有效的相似程度。")
        : new("旧版相似文字不能超过4096个字符，不能仅含空白、换行或无效字符；请确认旧版相似方式。");
}
