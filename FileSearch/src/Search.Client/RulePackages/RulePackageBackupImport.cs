using Search.Client;
using Search.Contracts;

namespace Search.Client.RulePackages;

/// <summary>Prepares additive identities and organization without writing either store.</summary>
internal static class RulePackageBackupImport
{
    internal sealed record Prepared(RuleSet[] Rules, Dictionary<string, RuleOrganization> Organization);

    internal static Prepared Prepare(RulePackageBackupFile.Backup backup, RuleSet[] selected, RuleSet[] existing,
        IReadOnlyCollection<string> reservedOrganizationIds)
    {
        ArgumentNullException.ThrowIfNull(backup);
        ArgumentNullException.ThrowIfNull(selected);
        ArgumentNullException.ThrowIfNull(existing);
        ArgumentNullException.ThrowIfNull(reservedOrganizationIds);
        if (backup.Rules is null || backup.Organization is null || backup.Organization.Count != backup.Rules.Length ||
            backup.Rules.Any(rule => rule is null || !backup.Organization.ContainsKey(rule.Id)))
            throw new ArgumentException("规则备份缺少整理设置，请重新读取。");
        var source = RulePackageBackupFile.Decode(RulePackageBackupFile.Encode(backup.Rules, backup.Organization));
        var indices = source.Rules.Select((rule, index) => (rule, index)).ToDictionary(item => item.rule.Id, StringComparer.Ordinal);
        if (selected.Length == 0 || selected.Length > source.Rules.Length) throw new ArgumentException("请选择要导入的规则。");
        if (existing.Length > RuleSaveContract.MaximumRules || selected.Length > RuleSaveContract.MaximumRules - existing.Length)
            throw new ArgumentException("所选规则超过本机可保存的数量，请减少选择或整理已有规则。");
        if (selected.Length > RulePackageJournal.MaximumRules)
            throw new ArgumentException($"一次最多导入{RulePackageJournal.MaximumRules}个规则，请分批选择。");
        var chosen = new List<RuleSet>(selected.Length);
        var previous = -1;
        foreach (var rule in selected)
        {
            if (rule is null || !indices.TryGetValue(rule.Id, out var original) || original.index <= previous ||
                RuleSaveContract.Hash([rule]) != RuleSaveContract.Hash([original.rule]))
                throw new ArgumentException("所选规则与备份内容不一致，请重新选择。");
            chosen.Add(original.rule); previous = original.index;
        }
        var used = existing.Select(rule => rule.Id).Concat(source.Rules.Select(rule => rule.Id))
            .Concat(reservedOrganizationIds).ToHashSet(StringComparer.Ordinal);
        var mapped = new Dictionary<string, RuleOrganization>(StringComparer.Ordinal);
        var copies = new RuleSet[chosen.Count];
        for (var index = 0; index < chosen.Count; index++)
        {
            var original = chosen[index];
            string id;
            do { id = Guid.NewGuid().ToString("N"); } while (!used.Add(id));
            var value = source.Organization[original.Id];
            mapped.Add(id, new(value.Group, value.Tags.ToArray(), value.Enabled));
            copies[index] = original with { Id = id };
        }
        copies = RulePackageNames.NameNewImports(copies, existing);
        return new(copies, mapped);
    }
}
