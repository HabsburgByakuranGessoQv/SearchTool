using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Search.Contracts;

namespace Search.Client;

/// <summary>Bounded transport for rule contents and their saved organization; does not apply either.</summary>
public static class RulePackageBackupFile
{
    public const int MaximumBytes = 3 * 1024 * 1024;
    private const int MaximumPayloadBytes = 2 * 1024 * 1024;
    private static readonly JsonSerializerOptions Strict = new(Protocol.Json)
    { PropertyNameCaseInsensitive = false, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };
    private sealed record Organization([property: JsonRequired] string Group, [property: JsonRequired] string[] Tags,
        [property: JsonRequired] bool Enabled);
    private sealed record Entry([property: JsonRequired] string RuleId, [property: JsonRequired] Organization Organization);
    private sealed record Payload([property: JsonRequired] byte[] Rules, [property: JsonRequired] Entry[] Organization);
    private sealed record Envelope([property: JsonRequired] string Kind, [property: JsonRequired] int Format,
        [property: JsonRequired] string Sha256, [property: JsonRequired] byte[] Payload);

    public sealed record Backup(RuleSet[] Rules, IReadOnlyDictionary<string, RuleOrganizationInfo> Organization);

    public static byte[] Encode(RuleSet[] rules, IReadOnlyDictionary<string, RuleOrganizationInfo> organization)
    {
        ArgumentNullException.ThrowIfNull(rules);
        ArgumentNullException.ThrowIfNull(organization);
        var ruleBytes = RulePackageFile.Encode(rules);
        var ids = rules.Select(rule => rule.Id).ToHashSet(StringComparer.Ordinal);
        if (organization.Keys.Any(id => !ids.Contains(id)))
            throw new ArgumentException("整理设置与规则不一致。");
        var entries = rules.Select(rule =>
        {
            var value = RuleOrganizationContract.Normalize(organization.TryGetValue(rule.Id, out var saved) ? saved : RuleOrganizationInfo.Default);
            return new Entry(rule.Id, new(value.Group, value.Tags, value.Enabled));
        }).ToArray();
        return EncodePayload(new(ruleBytes, entries));
    }

    public static Backup Decode(byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        if (bytes.Length is < 2 or > MaximumBytes) throw new InvalidDataException("规则备份为空或过大。");
        try
        {
            using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = Protocol.Json.MaxDepth });
            RejectDuplicates(document.RootElement);
            var envelope = document.RootElement.Deserialize<Envelope>(Strict) ?? throw new JsonException();
            if (envelope.Kind != "rule-backup" || envelope.Format != 1 ||
                envelope.Payload is not { Length: > 0 and <= MaximumPayloadBytes })
                throw new InvalidDataException("规则备份格式或长度无效。");
            RuleSaveContract.ValidateHash(envelope.Sha256);
            if (Convert.ToHexString(SHA256.HashData(envelope.Payload)) != envelope.Sha256)
                throw new InvalidDataException("规则备份摘要不一致。");
            using var payloadDocument = JsonDocument.Parse(envelope.Payload, new JsonDocumentOptions { MaxDepth = Protocol.Json.MaxDepth });
            RejectDuplicates(payloadDocument.RootElement);
            var payload = payloadDocument.RootElement.Deserialize<Payload>(Strict) ?? throw new JsonException();
            if (!JsonSerializer.SerializeToUtf8Bytes(payload, Protocol.Json).AsSpan().SequenceEqual(envelope.Payload))
                throw new InvalidDataException("规则备份内容不是完整记录。");
            var rules = RulePackageFile.Decode(payload.Rules);
            if (payload.Organization is null || payload.Organization.Length != rules.Length)
                throw new InvalidDataException("规则备份的整理设置不完整。");
            var organization = new Dictionary<string, RuleOrganizationInfo>(StringComparer.Ordinal);
            for (var index = 0; index < rules.Length; index++)
            {
                var entry = payload.Organization[index];
                if (entry is null || entry.RuleId != rules[index].Id || entry.Organization is null)
                    throw new InvalidDataException("规则备份的整理设置与规则不一致。");
                var normalized = RuleOrganizationContract.Normalize(new(entry.Organization.Group, entry.Organization.Tags, entry.Organization.Enabled));
                if (normalized.Group != entry.Organization.Group || normalized.Enabled != entry.Organization.Enabled ||
                    !normalized.Tags.SequenceEqual(entry.Organization.Tags))
                    throw new InvalidDataException("规则备份的整理设置不是完整记录。");
                organization.Add(entry.RuleId, normalized);
            }
            return new(rules, organization);
        }
        catch (Exception error) when (error is JsonException or ArgumentException or InvalidOperationException or FormatException)
        { throw new InvalidDataException("规则备份结构无效或不受支持，未导入任何内容。", error); }
    }

    private static byte[] EncodePayload(Payload payload)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(payload, Protocol.Json);
        if (bytes.Length > MaximumPayloadBytes) throw new ArgumentException("规则备份过大。");
        var result = JsonSerializer.SerializeToUtf8Bytes(new Envelope("rule-backup", 1,
            Convert.ToHexString(SHA256.HashData(bytes)), bytes), Strict);
        if (result.Length > MaximumBytes) throw new ArgumentException("规则备份过大。");
        return result;
    }

    private static void RejectDuplicates(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in value.EnumerateObject())
            { if (!names.Add(property.Name)) throw new JsonException("重复字段。"); RejectDuplicates(property.Value); }
        }
        else if (value.ValueKind == JsonValueKind.Array)
            foreach (var item in value.EnumerateArray()) RejectDuplicates(item);
    }
}
