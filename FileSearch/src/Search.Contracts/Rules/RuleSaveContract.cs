using System.Security.Cryptography;
using System.Text.Json;

namespace Search.Contracts;

// Only raised before the rule replacement transaction changes any records.
public sealed class RuleTextPreservationException() : ArgumentException(MessageText)
{
    public const string Code = "RuleTextPreservation";
    public const string MessageText = "当前规则与保留的旧词表记录冲突，未保存。请复制为新规则后重试；原记录已保留。";
}

public static class RuleSaveContract
{
    public const int MaximumRules = 1000;

    public static void ValidateLegacyRowsSupport(RuleSet[] current, RuleSet[] requested, bool supported)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(requested);
        if (!supported && current.Concat(requested).Any(rule => rule.Condition.Type == ConditionType.LegacyMatchedRows ||
            rule.BodyTextSource?.CountMatchedRows == true))
            throw new ArgumentException("此规则集保留了旧词表逐行计数模式，请用支持该模式的版本修改或删除。");
    }

    public static void ValidateLegacyPerLineSupport(RuleSet[] current, RuleSet[] requested, bool supported)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(requested);
        if (!supported && current.Concat(requested).Any(rule =>
            rule.Condition is { Type: ConditionType.LegacyMatchedRows, BodyLineByLine: true }))
            throw new ArgumentException("此规则包含逐行判断的旧词表，请使用支持该规则的版本修改或删除。");
    }

    public static void ValidateSize(RuleSet[] rules)
    {
        if (JsonSerializer.SerializeToUtf8Bytes(rules, Protocol.Json).Length > 768 * 1024)
            throw new ArgumentException("规则集内容过多，请减少不再使用的词条。");
    }

    public static string Hash(RuleSet[] rules)
    {
        ArgumentNullException.ThrowIfNull(rules);
        return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(rules, Protocol.Json)));
    }

    public static void ValidateHash(string value)
    {
        if (value is null || value.Length != 64 || value.Any(character => !char.IsAsciiHexDigitUpper(character)))
            throw new ArgumentException("规则保存状态无效，请重新打开软件。", nameof(value));
    }

    public static string Token(Guid revision, RuleSet[] rules)
    {
        var value = System.Text.Encoding.ASCII.GetBytes(revision.ToString("N") + Hash(rules));
        return Convert.ToHexString(SHA256.HashData(value));
    }
}
