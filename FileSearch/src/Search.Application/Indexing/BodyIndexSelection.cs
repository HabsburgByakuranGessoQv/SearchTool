using System.Collections.ObjectModel;
using Search.Contracts;

namespace Search.Application.Indexing;

internal sealed record IndexSelectionBudget(int MaximumIndexes = 8, int MaximumSources = 100000,
    long MaximumSourceBytes = 64L * 1024 * 1024, long MaximumCandidateBytes = 128L * 1024 * 1024);

internal sealed class IndexSelectionLimitException : IOException
{
    internal IndexSelectionLimitException() : base("所选索引组合超过本次容量，请减少选择；已保存索引未改动。") { }
}

// One immutable local selection; no filesystem access, result rows or ownership
// of the underlying generations. Current discovery still defines result scope.
internal sealed class BodyIndexSelection
{
    private readonly ReadOnlyCollection<BodyIndexScanSnapshot> snapshots;
    private BodyIndexSelection(BodyIndexScanSnapshot[] snapshots) => this.snapshots = Array.AsReadOnly(snapshots);
    internal ReadOnlyCollection<BodyIndexScanSnapshot> Snapshots => snapshots;
    internal BodyIndexScanSnapshot Primary => snapshots[0];
    internal string[] Ids => snapshots.Select(item => item.Definition.Id).ToArray();
    internal bool Contains(string indexId) => snapshots.Any(item => item.Definition.Id == indexId);
    internal bool Contains(string indexId, string generationId) => snapshots.Any(item =>
        item.Definition.Id == indexId && item.Generation.GenerationId == generationId);
    internal BodyIndexScanSnapshot[] CopySnapshots() => snapshots.Select(item =>
        new BodyIndexScanSnapshot(BodyIndexDefinitionContract.Copy(item.Definition), item.Generation)).ToArray();

    internal static BodyIndexSelection Create(IEnumerable<BodyIndexScanSnapshot> source, IndexSelectionBudget? limits = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        var budget = limits ?? new();
        if (budget.MaximumIndexes is < 1 or > 8 || budget.MaximumSources is < 1 or > 100000 ||
            budget.MaximumSourceBytes is < 1 or > 64L * 1024 * 1024 ||
            budget.MaximumCandidateBytes is < 1 or > 128L * 1024 * 1024)
            throw new ArgumentException("索引组合预算无效。");
        var values = new List<BodyIndexScanSnapshot>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        long sources = 0, sourceBytes = 0, candidateBytes = 0;
        foreach (var item in source)
        {
            if (item is null || item.Generation is null) throw new ArgumentException("索引组合缺少已确认代次。");
            var definition = BodyIndexDefinitionContract.Copy(item.Definition);
            if (!ids.Add(definition.Id) || item.Generation.IndexId != definition.Id ||
                item.Generation.DefinitionHash != BodyIndexDefinitionContract.Fingerprint(definition.Scope))
                throw new ArgumentException("索引组合包含重复身份或不一致的范围。");
            sources = checked(sources + item.Generation.Sources.Entries.Count);
            sourceBytes = checked(sourceBytes + item.Generation.Sources.AccountedBytes);
            candidateBytes = checked(candidateBytes + item.Generation.Candidates.AccountedBytes);
            if (values.Count >= budget.MaximumIndexes || sources > budget.MaximumSources ||
                sourceBytes > budget.MaximumSourceBytes || candidateBytes > budget.MaximumCandidateBytes)
                throw new IndexSelectionLimitException();
            values.Add(new(definition, item.Generation));
        }
        if (values.Count == 0) throw new ArgumentException("请选择至少一个索引。");
        return new(values.OrderBy(item => item.Definition.Id, StringComparer.Ordinal).ToArray());
    }

    internal BodyIndexSelection Replace(BodyIndexScanSnapshot replacement)
    {
        ArgumentNullException.ThrowIfNull(replacement);
        if (!Contains(replacement.Definition.Id)) throw new ArgumentException("替换的索引不在当前组合中。");
        return Create(snapshots.Select(item => item.Definition.Id == replacement.Definition.Id ? replacement : item));
    }
    internal BodyIndexSelection? Retain(Func<BodyIndexScanSnapshot, bool> keep)
    {
        var retained = snapshots.Where(keep).ToArray();
        return retained.Length == 0 ? null : Create(retained);
    }
}

