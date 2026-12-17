using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Search.Client;
using Search.Client.ConditionFiles;
using Search.Contracts;

namespace Search.Client.RulePackages;

internal enum RulePackageAction { Import, Rollback }
internal sealed record PendingRulePackage(
    [property: JsonRequired] string OperationId, [property: JsonRequired] RulePackageAction Action,
    [property: JsonRequired] ImportedRuleIdentity[] Rules);
internal sealed record RulePackageJournalState(ImportedRuleIdentity[] LastConfirmed, PendingRulePackage? Pending);

/// <summary>One pending operation plus the latest confirmed additive batch. Never sends a rule write.</summary>
internal sealed class RulePackageJournal(string dataDirectory)
{
    internal const int MaximumRules = 1024;
    private const int MaximumBytes = 1024 * 1024;
    private sealed record Document([property: JsonRequired] int Format,
        [property: JsonRequired] ImportedRuleIdentity[] LastConfirmed, [property: JsonRequired] PendingRulePackage? Pending);
    private sealed record Snapshot(string? Stamp, Document Document);
    private static readonly JsonSerializerOptions Json = new(Protocol.Json)
    { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, PropertyNameCaseInsensitive = false };
    private readonly string directory = LocalEndpoint.ValidateDataDirectory(dataDirectory);
    private string PathName => LocalPath.Validate(Path.Combine(directory, "rule-package-journal.json"));
    internal Action? BeforePublish { get; set; }

    internal RulePackageJournalState Load()
    {
        var document = Read().Document;
        return new(document.LastConfirmed.ToArray(), Copy(document.Pending));
    }
    internal PendingRulePackage BeginImport(RuleSet[] rules) => Begin(RulePackageAction.Import, RulePackageRollback.Capture(rules));
    internal PendingRulePackage BeginImport(RuleSet[] rules, IReadOnlyDictionary<string, RuleOrganization> organization) =>
        Begin(RulePackageAction.Import, RulePackageRollback.Capture(rules, organization));
    internal PendingRulePackage BeginRollback(ImportedRuleIdentity[] rules) => Begin(RulePackageAction.Rollback, rules);

    // Keep the journal stable while the corresponding organization batch is written.
    internal FileStream GuardPending(PendingRulePackage expected)
    {
        ArgumentNullException.ThrowIfNull(expected);
        var gate = Lock();
        try
        {
            if (!Same(Read().Document.Pending, expected)) throw new IOException("规则包登记已变化，未写入整理设置。");
            return gate;
        }
        catch { gate.Dispose(); throw; }
    }

    private PendingRulePackage Begin(RulePackageAction action, ImportedRuleIdentity[] rules)
    {
        ValidateRules(rules, allowEmpty: false);
        using var gate = Lock(); var current = Read();
        if (current.Document.Pending is not null) throw new IOException("已有持久未确认规则包操作，请先只读核对。");
        if (action == RulePackageAction.Rollback && !current.Document.LastConfirmed.SequenceEqual(rules))
            throw new IOException("最近已确认导入登记已变化，请重新读取后选择。");
        var pending = new PendingRulePackage(Guid.NewGuid().ToString("N"), action, rules.ToArray());
        Write(current, current.Document with { Pending = pending });
        return Copy(pending)!;
    }

    // applied=false is only for a known non-executed response (e.g. CAS conflict),
    // never for timeout, absence, transport failure or an unrecognized receipt.
    internal void Resolve(PendingRulePackage expected, bool applied)
    {
        using var gate = Lock(); var current = Read();
        if (!Same(current.Document.Pending, expected)) throw new IOException("规则包操作登记已变化，未清除其他操作。");
        var last = !applied ? current.Document.LastConfirmed :
            expected.Action == RulePackageAction.Import ? expected.Rules.ToArray() : [];
        Write(current, new(1, last, null));
    }

    // Explicitly ending observation makes no assertion about the write outcome.
    internal void EndObservation(PendingRulePackage expected)
    {
        using var gate = Lock(); var current = Read();
        if (!Same(current.Document.Pending, expected)) throw new IOException("规则包登记已变化，未结束另一操作。");
        Write(current, current.Document with { Pending = null });
    }

    internal static bool ConfirmPresent(RuleSet[] current, ImportedRuleIdentity[] expected)
    {
        var result = InspectImport(current, expected);
        return result.Missing == 0 && result.Changed == 0;
    }

    internal static (int Matching, int Missing, int Changed) InspectImport(RuleSet[] current, ImportedRuleIdentity[] expected)
    {
        ValidateRules(expected, allowEmpty: false);
        if (current.Any(rule => rule is null) || current.Select(rule => rule.Id).Distinct(StringComparer.Ordinal).Count() != current.Length)
            throw new IOException("当前规则快照不完整。");
        var byId = current.ToDictionary(rule => rule.Id, StringComparer.Ordinal);
        var matching = 0; var missing = 0; var changed = 0;
        foreach (var identity in expected)
        {
            if (!byId.TryGetValue(identity.Id, out var rule)) missing++;
            else if (RuleSaveContract.Hash([rule]) == identity.Hash) matching++;
            else changed++;
        }
        return (matching, missing, changed);
    }
    private static bool Same(PendingRulePackage? actual, PendingRulePackage expected) =>
        actual is not null && actual.OperationId == expected.OperationId && actual.Action == expected.Action &&
        actual.Rules.SequenceEqual(expected.Rules);
    private static PendingRulePackage? Copy(PendingRulePackage? value) => value is null ? null : value with { Rules = value.Rules.ToArray() };
    private FileStream Lock()
    {
        Directory.CreateDirectory(LocalPath.Validate(directory));
        return new FileStream(LocalPath.Validate(PathName + ".lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }
    private Snapshot Read()
    {
        try
        {
            using var input = new FileStream(PathName, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (input.Length is < 2 or > MaximumBytes) throw new IOException("规则包登记大小无效。");
            var bytes = new byte[(int)input.Length]; input.ReadExactly(bytes);
            if (input.ReadByte() != -1) throw new IOException("规则包登记读取期间变化。");
            using var parsed = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 6 });
            RejectDuplicates(parsed.RootElement);
            var document = parsed.RootElement.Deserialize<Document>(Json) ?? throw new JsonException();
            Validate(document);
            return new(Convert.ToHexString(SHA256.HashData(bytes)), document);
        }
        catch (FileNotFoundException) { return new(null, new(1, [], null)); }
        catch (DirectoryNotFoundException) { return new(null, new(1, [], null)); }
        catch (Exception error) when (error is JsonException or ArgumentException or InvalidOperationException)
        { throw new IOException("规则包登记无效，原记录保留，不能当作空记录覆盖。", error); }
    }
    private void Write(Snapshot expected, Document document)
    {
        Validate(document);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(document, Json);
        if (bytes.Length > MaximumBytes) throw new IOException("规则包登记超过1MiB，未提交规则操作。");
        using var temporary = OwnedTemporaryFile.Create(LocalPath.Validate(PathName + "." + Guid.NewGuid().ToString("N") + ".tmp"));
        try
        {
            using (var output = temporary.OpenWrite()) { output.Write(bytes); output.Flush(true); }
            BeforePublish?.Invoke();
            if (Read().Stamp != expected.Stamp) throw new IOException("规则包登记已被其他操作修改，请重新读取。");
            temporary.Rename(PathName, replace: expected.Stamp is not null);
        }
        catch (Exception error)
        {
            try { temporary.Delete(); }
            catch (Exception cleanup) when (cleanup is not OutOfMemoryException) { error.Data["RulePackageJournalCleanup"] = cleanup.Message; }
            throw;
        }
    }
    private static void Validate(Document value)
    {
        if (value.Format != 1) throw new IOException("规则包登记版本不支持。");
        ValidateRules(value.LastConfirmed, allowEmpty: true);
        if (value.Pending is { } pending)
        {
            if (!Guid.TryParseExact(pending.OperationId, "N", out var operation) || operation == Guid.Empty || !Enum.IsDefined(pending.Action))
                throw new ArgumentException("规则包操作身份无效。");
            ValidateRules(pending.Rules, allowEmpty: false);
            if (pending.Action == RulePackageAction.Rollback && !value.LastConfirmed.SequenceEqual(pending.Rules))
                throw new ArgumentException("撤销登记与最近确认导入不一致。");
        }
    }
    private static void ValidateRules(ImportedRuleIdentity[]? rules, bool allowEmpty)
    {
        if (rules is null || rules.Length > MaximumRules || !allowEmpty && rules.Length == 0 ||
            rules.Any(rule => rule is null || !Guid.TryParseExact(rule.Id, "N", out var id) || id == Guid.Empty ||
                string.IsNullOrWhiteSpace(rule.Name) || rule.Name.Length > 200 || rule.Name.Any(char.IsControl) ||
                !PreviewLayoutContract.WellFormed(rule.Name) || rule.Hash is not { Length: 64 } || !rule.Hash.All(char.IsAsciiHexDigitUpper) ||
                rule.OrganizationHash is { } hash && (hash.Length != 64 || !hash.All(char.IsAsciiHexDigitUpper))) ||
            rules.Select(rule => rule.Id).Distinct(StringComparer.Ordinal).Count() != rules.Length)
            throw new ArgumentException("规则包登记的规则身份、名称、摘要或数量无效。");
    }
    private static void RejectDuplicates(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var field in value.EnumerateObject())
            { if (!names.Add(field.Name)) throw new JsonException("重复字段。"); RejectDuplicates(field.Value); }
        }
        else if (value.ValueKind == JsonValueKind.Array) foreach (var child in value.EnumerateArray()) RejectDuplicates(child);
    }
}
