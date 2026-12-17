using System.IO;
using System.Text.Json;
using Search.Client;
using Search.Client.ConditionFiles;
using Search.Contracts;

namespace Search.Client.RulePackages;

internal sealed record RuleOrganization(string Group, string[] Tags, bool Enabled)
{
    internal static RuleOrganization Default => new("", [], true);
    internal RuleOrganization Copy() => this with { Tags = Tags.ToArray() };
}

internal sealed class RuleOrganizationConflictException(Dictionary<string, RuleOrganization> current) : IOException("规则的分组、标记或启停设置已发生变化。")
{
    internal Dictionary<string, RuleOrganization> Current { get; } = current;
}

internal sealed class RuleOrganizationRollbackGuardException(string message, Exception? inner = null) : IOException(message, inner) { }

internal sealed class DesktopRuleOrganizationFile(string dataDirectory)
{
    internal const int MaximumBytes = RuleOrganizationContract.MaximumBytes;
    private readonly string directory = LocalEndpoint.ValidateDataDirectory(dataDirectory);

    internal Dictionary<string, RuleOrganization> Load()
    {
        try
        {
            using var input = new FileStream(LocalPath.Validate(Path.Combine(directory, "rule-organization.json")), FileMode.Open, FileAccess.Read, FileShare.Read);
            var length = input.Length;
            if (length is 0 or > MaximumBytes) throw new IOException("规则整理设置无法读取。");
            var bytes = new byte[(int)length];
            input.ReadExactly(bytes);
            if (input.ReadByte() != -1) throw new IOException("规则整理设置读取期间发生变化，请重试。");
            return RuleOrganizationContract.ReadLegacy(bytes).ToDictionary(pair => pair.Key,
                pair => new RuleOrganization(pair.Value.Group, pair.Value.Tags.ToArray(), pair.Value.Enabled), StringComparer.Ordinal);
        }
        catch (FileNotFoundException) { return new(StringComparer.Ordinal); }
        catch (DirectoryNotFoundException) { return new(StringComparer.Ordinal); }
        catch (Exception error) when (error is JsonException or ArgumentException)
        { throw new IOException("规则整理设置无法读取。", error); }
    }

    internal void Save(IReadOnlyDictionary<string, RuleOrganization> entries, Guid? temporaryId = null)
    {
        ArgumentNullException.ThrowIfNull(entries);
        if (entries.Count > RuleOrganizationContract.MaximumRules) throw new ArgumentException("规则整理项目过多。");
        var values = entries.OrderBy(entry => entry.Key, StringComparer.Ordinal).Select(entry =>
        {
            ValidateId(entry.Key);
            var value = Normalize(entry.Value);
            return new { id = entry.Key, group = value.Group, tags = value.Tags, enabled = value.Enabled };
        }).ToArray();
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new { rules = values });
        if (bytes.Length > MaximumBytes) throw new IOException("规则整理设置过多，请减少分组或标记。");
        var path = LocalPath.Validate(Path.Combine(directory, "rule-organization.json"));
        Directory.CreateDirectory(LocalPath.Validate(directory));
        var temporary = path + "." + (temporaryId ?? Guid.NewGuid()).ToString("N") + ".tmp";
        OwnedTemporaryFile? owned = null;
        try
        {
            owned = OwnedTemporaryFile.Create(LocalPath.Validate(temporary));
            using (var output = owned.OpenWrite())
            { output.Write(bytes); output.Flush(flushToDisk: true); }
            LocalPath.Validate(path); owned.Rename(path, replace: true);
        }
        catch (Exception error)
        {
            if (owned is not null)
                try { owned.Delete(); }
                catch (Exception cleanup) when (cleanup is not OutOfMemoryException) { error.Data["RuleOrganizationTemporaryCleanup"] = cleanup.Message; }
            throw;
        }
        finally { owned?.Dispose(); }
    }

    internal Dictionary<string, RuleOrganization> Update(string id, RuleOrganization expected, RuleOrganization requested)
    {
        ValidateId(id);
        expected = Normalize(expected); requested = Normalize(requested);
        Directory.CreateDirectory(LocalPath.Validate(directory));
        var lockPath = LocalPath.Validate(Path.Combine(directory, "rule-organization.lock"));
        using var writeLock = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var current = Load();
        var existing = current.TryGetValue(id, out var value) ? value : RuleOrganization.Default;
        if (Same(existing, requested)) return current;
        if (!Same(existing, expected)) throw new RuleOrganizationConflictException(current);
        RequireNoPendingPackage([id]);
        if (Same(requested, RuleOrganization.Default)) current.Remove(id);
        else current[id] = requested.Copy();
        Save(current);
        return current;
    }

    internal FileStream GuardUnchangedImports(IReadOnlyCollection<string> ids)
        => GuardUnchangedImports(ids.Select(id => new ImportedRuleIdentity(id, "", "")).ToArray());

    internal FileStream GuardUnchangedImports(IReadOnlyCollection<ImportedRuleIdentity> imported, bool forImport = false)
    {
        ArgumentNullException.ThrowIfNull(imported);
        if (imported.Count is < 1 or > RulePackageJournal.MaximumRules || imported.Any(rule => rule is null) ||
            imported.Select(rule => rule.Id).Distinct(StringComparer.Ordinal).Count() != imported.Count)
            throw new ArgumentException("导入规则身份无效。");
        foreach (var rule in imported) ValidateId(rule.Id);
        Directory.CreateDirectory(LocalPath.Validate(directory));
        var lockPath = LocalPath.Validate(Path.Combine(directory, "rule-organization.lock"));
        var guard = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        try
        {
            var current = Load();
            if (imported.Any(rule =>
            {
                var value = current.TryGetValue(rule.Id, out var saved) ? saved : RuleOrganization.Default;
                return rule.OrganizationHash is null ? !Same(value, RuleOrganization.Default) :
                    RulePackageRollback.HashOrganization(value) != rule.OrganizationHash;
            }))
                throw new IOException(forImport
                    ? "导入规则的分组、标记或启停设置与备份不一致，不能确认导入；请检查整理设置。"
                    : "导入规则的分组、标记或启停设置已修改，不能整批撤销；请检查规则后单独处理。");
            return guard;
        }
        catch { guard.Dispose(); throw; }
    }

    // New rule identities receive their saved organization before rule publication.
    internal Dictionary<string, RuleOrganization> AddImported(IReadOnlyDictionary<string, RuleOrganization> entries,
        PendingRulePackage? pending = null)
    {
        ArgumentNullException.ThrowIfNull(entries);
        if (entries.Count is < 1 or > RulePackageJournal.MaximumRules) throw new ArgumentException("导入规则数量无效。");
        var additions = new Dictionary<string, RuleOrganization>(StringComparer.Ordinal);
        foreach (var (id, value) in entries)
        {
            ValidateId(id);
            additions.Add(id, Normalize(value));
        }
        Directory.CreateDirectory(LocalPath.Validate(directory));
        var lockPath = LocalPath.Validate(Path.Combine(directory, "rule-organization.lock"));
        using var writeLock = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var current = Load();
        var nonDefault = additions.Where(entry => !Same(entry.Value, RuleOrganization.Default)).ToArray();
        if (current.Count + nonDefault.Length > RuleOrganizationContract.MaximumRules || additions.Keys.Any(current.ContainsKey))
            throw new IOException("规则整理设置已变化或数量过多，未导入设置。");
        using var pendingGuard = pending is null ? null : new RulePackageJournal(directory).GuardPending(pending);
        if (pending is null) RequireNoPendingPackage(additions.Keys.ToArray());
        else if (pending.Action != RulePackageAction.Import || pending.Rules.Length != additions.Count ||
            pending.Rules.Any(rule => !additions.TryGetValue(rule.Id, out var value) ||
                rule.OrganizationHash != RulePackageRollback.HashOrganization(value)))
            throw new IOException("整理设置与待确认的导入登记不一致，未写入设置。");
        foreach (var (id, value) in nonDefault) current.Add(id, value.Copy());
        if (nonDefault.Length != 0) Save(current);
        return current;
    }

    internal Dictionary<string, RuleOrganization> SetEnabled(
        IReadOnlyDictionary<string, RuleOrganization> expected, bool enabled)
    {
        ArgumentNullException.ThrowIfNull(expected);
        if (expected.Count is < 1 or > RuleOrganizationContract.MaximumRules) throw new ArgumentException("请选择要操作的规则集。");
        var snapshot = new Dictionary<string, RuleOrganization>(StringComparer.Ordinal);
        foreach (var (id, value) in expected)
        {
            ValidateId(id);
            snapshot.Add(id, Normalize(value));
        }
        Directory.CreateDirectory(LocalPath.Validate(directory));
        var lockPath = LocalPath.Validate(Path.Combine(directory, "rule-organization.lock"));
        using var writeLock = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var current = Load();
        foreach (var (id, original) in snapshot)
        {
            var value = current.TryGetValue(id, out var existing) ? existing : RuleOrganization.Default;
            if (value.Enabled != enabled && !Same(value, original)) throw new RuleOrganizationConflictException(current);
        }
        var changing = snapshot.Keys.Where(id => (current.TryGetValue(id, out var value) ? value : RuleOrganization.Default).Enabled != enabled).ToArray();
        if (changing.Length != 0) RequireNoPendingPackage(changing);
        var changed = false;
        foreach (var (id, _) in snapshot)
        {
            var value = current.TryGetValue(id, out var existing) ? existing : RuleOrganization.Default;
            if (value.Enabled == enabled) continue;
            var requested = value with { Enabled = enabled };
            if (Same(requested, RuleOrganization.Default)) current.Remove(id);
            else current[id] = requested;
            changed = true;
        }
        if (changed) Save(current);
        return current;
    }

    private void RequireNoPendingPackage(IReadOnlyCollection<string> ids)
    {
        PendingRulePackage? pending;
        try { pending = new RulePackageJournal(directory).Load().Pending; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        { throw new RuleOrganizationRollbackGuardException("无法核对规则包待确认操作，暂不能修改整理设置。请在规则包菜单重新读取；若仍无法读取，请保留原记录。", error); }
        if (pending?.Action == RulePackageAction.Rollback && pending.Rules.Any(rule => ids.Contains(rule.Id, StringComparer.Ordinal)))
            throw new RuleOrganizationRollbackGuardException("该规则的导入撤销结果尚未确认，暂不能修改分组、标记或启停。请先核对规则包撤销结果。");
        if (pending?.Action == RulePackageAction.Import && pending.Rules.Any(rule => rule.OrganizationHash is not null && ids.Contains(rule.Id, StringComparer.Ordinal)))
            throw new RuleOrganizationRollbackGuardException("该规则的备份导入结果尚未确认，暂不能修改分组、标记或启停。请先核对规则包保存。");
    }

    private static bool Same(RuleOrganization first, RuleOrganization second) =>
        first.Group == second.Group && first.Enabled == second.Enabled && first.Tags.SequenceEqual(second.Tags, StringComparer.Ordinal);

    internal static RuleOrganization Normalize(RuleOrganization value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var normalized = RuleOrganizationContract.Normalize(new(value.Group, value.Tags, value.Enabled));
        return new(normalized.Group, normalized.Tags, normalized.Enabled);
    }

    private static void ValidateId(string id)
    {
        if (string.IsNullOrWhiteSpace(id) || id.Length > 256 || !PreviewLayoutContract.WellFormed(id)) throw new ArgumentException("规则标识无效。");
    }
}
