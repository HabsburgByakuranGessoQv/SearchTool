using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Search.Contracts;

namespace Search.Client.RulePackages;

internal sealed record ImportedRuleIdentity(string Id, string Name, string Hash)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? OrganizationHash { get; init; }
}
internal static class RulePackageRollback
{
    internal static ImportedRuleIdentity[] Capture(RuleSet[] rules)
    {
        if (rules.Length == 0 || rules.Any(rule => rule is null) || rules.Select(rule => rule.Id).Distinct(StringComparer.Ordinal).Count() != rules.Length)
            throw new ArgumentException("导入批次身份不完整。");
        return rules.Select(rule => new ImportedRuleIdentity(rule.Id, rule.Name, RuleSaveContract.Hash([rule]))).ToArray();
    }

    internal static ImportedRuleIdentity[] Capture(RuleSet[] rules, IReadOnlyDictionary<string, RuleOrganization> organization)
    {
        ArgumentNullException.ThrowIfNull(organization);
        var captured = Capture(rules);
        if (organization.Count != captured.Length || captured.Any(rule => !organization.ContainsKey(rule.Id)))
            throw new ArgumentException("导入规则与整理设置不一致。");
        return captured.Select(rule => rule with { OrganizationHash = HashOrganization(organization[rule.Id]) }).ToArray();
    }

    internal static string HashOrganization(RuleOrganization value)
    {
        var normalized = DesktopRuleOrganizationFile.Normalize(value);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new RuleOrganizationInfo(normalized.Group, normalized.Tags, normalized.Enabled), Protocol.Json);
        return Convert.ToHexString(SHA256.HashData(bytes));
    }

    internal static RuleSet[] Prepare(RuleSet[] current, ImportedRuleIdentity[] imported)
    {
        if (imported.Length == 0 || imported.Any(item => item is null || item.Id is null) ||
            imported.Select(item => item.Id).Distinct(StringComparer.Ordinal).Count() != imported.Length ||
            current.Any(rule => rule is null || rule.Id is null) || current.Select(rule => rule.Id).Distinct(StringComparer.Ordinal).Count() != current.Length)
            throw new ArgumentException("撤销批次或当前规则身份不完整。");
        var currentById = current.ToDictionary(rule => rule.Id, StringComparer.Ordinal);
        foreach (var identity in imported)
        {
            if (!currentById.TryGetValue(identity.Id, out var rule) || RuleSaveContract.Hash([rule]) != identity.Hash)
                throw new IOException("该导入批次已有规则缺失或被修改，不能整批撤销；未移除任何规则。");
        }
        var ids = imported.Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
        return current.Where(rule => !ids.Contains(rule.Id)).ToArray();
    }

    internal static bool ConfirmAbsent(RuleSet[] current, ImportedRuleIdentity[] imported)
    {
        if (current.Any(rule => rule is null) || current.Select(rule => rule.Id).Distinct(StringComparer.Ordinal).Count() != current.Length)
            throw new IOException("当前规则快照身份不完整。");
        var currentIds = current.Select(rule => rule.Id).ToHashSet(StringComparer.Ordinal);
        return imported.Length > 0 && imported.All(item => !currentIds.Contains(item.Id));
    }
}
