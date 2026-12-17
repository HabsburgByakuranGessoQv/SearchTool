using Search.Contracts;

namespace Search.Application;

// Optional, read-only access used by portable exports. It does not grant the
// exported task any authority to resume or resolve its original source scope.
public interface IPortableResultSource
{
    JobInfo ReadPortableJob(string jobId, long boundary, CancellationToken cancellationToken = default);
    PortableResultSourcePage ReadPortableVersions(string jobId, long boundary,
        IReadOnlyList<ResultMemberReference> selected, bool includeHistory, long afterSequence = 0,
        int pageSize = PortableResultSourceContract.PageSize, CancellationToken cancellationToken = default);
}

public sealed record PortableResultSourcePage(PortableWorkspaceResult[] Items, long? NextSequence);

public static class PortableResultSourceContract
{
    public const int PageSize = 64;
    public const int MaximumPageBytes = 8 * 1024 * 1024;

    public static ResultMemberReference[] CopySelection(string jobId, long boundary,
        IReadOnlyList<ResultMemberReference> selected, long afterSequence, int pageSize)
    {
        if (string.IsNullOrWhiteSpace(jobId) || jobId.Length > 256 || jobId.Contains('\0') ||
            !PreviewLayoutContract.WellFormed(jobId) || boundary < 1 || afterSequence < 0 || afterSequence > boundary ||
            pageSize is < 1 or > PageSize || selected is null || selected.Count is < 1 or > ResultScopeContract.BatchSize)
            throw new ArgumentException("会话来源范围无效。");
        var copy = selected.ToArray();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var sequences = new HashSet<long>();
        foreach (var member in copy)
        {
            ResultScopeContract.ValidateMember(member, boundary);
            if (!ids.Add(member.ItemId) || !sequences.Add(member.Sequence)) throw new ArgumentException("会话来源重复。");
        }
        return copy;
    }
}
