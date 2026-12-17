using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Search.Contracts;

namespace Search.Client;

/// <summary>Native, bounded rule-content transport. Does not execute or save rules.</summary>
public static class RulePackageFile
{
    public const int MaximumBytes = 1100 * 1024;
    // Rule package semantics did not change with the scan-location protocol update.
    public const int PackageProtocolVersion = 151;
    private static readonly JsonSerializerOptions Strict = new(Protocol.Json)
    { PropertyNameCaseInsensitive = false, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };
    private sealed record Envelope([property: JsonRequired] int Format, [property: JsonRequired] int ProtocolVersion,
        [property: JsonRequired] string Sha256, [property: JsonRequired] byte[] Rules);

    public static byte[] Encode(RuleSet[] rules)
    {
        ArgumentNullException.ThrowIfNull(rules);
        RuleSaveContract.ValidateSize(rules);
        var payload = JsonSerializer.SerializeToUtf8Bytes(rules, Protocol.Json);
        ValidateRules(rules);
        if (rules.Any(rule => LegacyFuzzyBudget.ExceededExpanded(rule.Condition)))
            throw new ArgumentException("规则内容包含当前版本不支持的近似条件数量。");
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new Envelope(1, PackageProtocolVersion,
            Convert.ToHexString(SHA256.HashData(payload)), payload), Strict);
        if (bytes.Length > MaximumBytes) throw new ArgumentException("规则内容包过大。");
        return bytes;
    }

    public static RuleSet[] Decode(byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        if (bytes.Length is < 2 or > MaximumBytes) throw new InvalidDataException("规则内容包为空或过大。");
        try
        {
            using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = Protocol.Json.MaxDepth });
            RejectDuplicates(document.RootElement);
            var envelope = document.RootElement.Deserialize<Envelope>(Strict) ?? throw new JsonException();
            // Older packages cannot contain the newly supported counted-row/per-line combination.
            if (envelope.Format != 1 || envelope.ProtocolVersion < 130 || envelope.ProtocolVersion > Protocol.Version)
                throw new InvalidDataException("规则内容包版本与当前程序不一致，未导入任何内容。");
            RuleSaveContract.ValidateHash(envelope.Sha256);
            if (envelope.Rules is not { Length: > 0 and <= 768 * 1024 } ||
                Convert.ToHexString(SHA256.HashData(envelope.Rules)) != envelope.Sha256)
                throw new InvalidDataException("规则内容包摘要或长度不一致。");
            using var payload = JsonDocument.Parse(envelope.Rules, new JsonDocumentOptions { MaxDepth = Protocol.Json.MaxDepth });
            RejectDuplicates(payload.RootElement);
            var rules = payload.RootElement.Deserialize<RuleSet[]>(Strict) ?? throw new JsonException();
            ValidateRules(rules);
            if (envelope.ProtocolVersion < 145 && rules.Any(rule =>
                rule.Condition.Type == ConditionType.LegacyMatchedRows && rule.Condition.BodyLineByLine))
                throw new InvalidDataException("规则内容包包含与其版本不符的逐行条件，未导入任何内容。");
            if (envelope.ProtocolVersion < 147 && rules.Any(rule => LegacyFuzzyBudget.Exceeded(rule.Condition)))
                throw new InvalidDataException("规则内容包包含与其版本不符的近似条件数量，未导入任何内容。");
            if (envelope.ProtocolVersion < 151 && rules.Any(rule => LegacyFuzzyBudget.Exceeded147(rule.Condition)) ||
                envelope.ProtocolVersion >= 151 && rules.Any(rule => LegacyFuzzyBudget.ExceededExpanded(rule.Condition)))
                throw new InvalidDataException("规则内容包包含与其版本不符的近似条件数量，未导入任何内容。");
            // Native packages use one canonical payload, preventing omitted defaults or
            // permissive enum/number representations from changing executable meaning.
            if (!JsonSerializer.SerializeToUtf8Bytes(rules, Protocol.Json).AsSpan().SequenceEqual(envelope.Rules))
                throw new InvalidDataException("规则内容包并非当前版本的完整规范记录。");
            return rules;
        }
        catch (Exception error) when (error is JsonException or ArgumentException or InvalidOperationException or FormatException)
        { throw new InvalidDataException("规则内容包结构无效或不受支持，未导入任何内容。", error); }
    }

    private static void ValidateRules(RuleSet[] rules)
    {
        if (rules.Length == 0) throw new ArgumentException("没有可传输的规则集。");
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var rule in rules)
        {
            if (rule is null || string.IsNullOrWhiteSpace(rule.Id) || !ids.Add(rule.Id) ||
                string.IsNullOrWhiteSpace(rule.Name) || rule.Condition is null)
                throw new ArgumentException("规则内容缺少身份、名称或条件，或含重复身份。");
            ScanPathTextContract.ValidateRequest(new ScanRequest { SelectedRules = [rule] });
        }
        RuleSaveContract.ValidateSize(rules);
    }

    private static void RejectDuplicates(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var field in value.EnumerateObject())
            { if (!names.Add(field.Name)) throw new JsonException("重复字段。"); RejectDuplicates(field.Value); }
        }
        else if (value.ValueKind == JsonValueKind.Array)
            foreach (var child in value.EnumerateArray()) RejectDuplicates(child);
    }
}
