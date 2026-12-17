using Search.Contracts;

namespace Search.Application.Indexing;

// One ephemeral query, no database/history/recovery identity. Full matcher rows
// are reduced immediately to bounded display facts; raw evidence is not retained.
internal sealed class BodyIndexQueryMemoryStore : IResultStore, IResultBatchCommitStore
{
    private readonly object gate = new();
    private readonly HashSet<string> itemIds = new(StringComparer.Ordinal);
    private readonly List<BodyIndexQueryRow> rows = [];
    private JobInfo? job;
    private long bytes, eligible;
    private bool disposed;

    public JobInfo CreateJob(JobInfo value)
    {
        lock (gate)
        {
            EnsureOpen();
            if (job is not null) throw new InvalidOperationException("输入预查存储只接收一个临时请求。");
            job = value; return value;
        }
    }
    public void UpdateJob(JobInfo value)
    {
        lock (gate)
        {
            RequireJob(value.Id);
            job = value with { Processed = job!.Processed, Matches = job.Matches, Issues = job.Issues,
                Undetermined = job.Undetermined, LastSequence = job.LastSequence };
        }
    }
    public JobInfo? GetJob(string id) { lock (gate) { EnsureOpen(); return job?.Id == id ? job : null; } }
    public JobInfo? GetJobByCommandId(string id) { lock (gate) { EnsureOpen(); return job?.CommandId == id ? job : null; } }
    public JobInfo[] RecentJobs() { lock (gate) { EnsureOpen(); return job is null ? [] : [job]; } }
    public void MarkInterruptedJobsForRecovery() { lock (gate) { EnsureOpen(); if (job is not null) throw Unsupported(); } }
    public long Commit(string id, IReadOnlyList<ResultItem> batch) => CommitWithFacts(id, batch).Sequence;
    public BatchCommitReceipt CommitWithFacts(string id, IReadOnlyList<ResultItem> batch)
    {
        lock (gate)
        {
            RequireJob(id);
            if (batch.Count > 64 || itemIds.Count > BodyIndexQueryContract.MaximumSources - batch.Count)
                throw new IOException("输入预查来源超过预算，请使用正式扫描。");
            var incoming = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in batch)
                if (item.JobId != id || !incoming.Add(item.Id) || itemIds.Contains(item.Id) || item.IsDirectory ||
                    item.ArchiveMember is not null || item.MailAttachment is not null)
                    throw new InvalidDataException("输入预查结果身份不一致或重复。");
            var processed = job!.Processed; var matches = job.Matches; var issues = job.Issues; var unknown = job.Undetermined;
            foreach (var item in batch)
            {
                itemIds.Add(item.Id); processed++;
                if (item.Match == MatchStatus.Matched) matches++;
                if (item.Coverage != ReadCoverage.Complete) issues++;
                if (item.Match == MatchStatus.Undetermined) unknown++;
                if (item.Match == MatchStatus.NotMatched && item.Coverage == ReadCoverage.Complete) continue;
                eligible++;
                var reason = Short(item.Reason);
                var charge = 256L + 2L * (item.Path.Length + (reason?.Length ?? 0));
                if (rows.Count < BodyIndexQueryContract.MaximumRows && charge <= BodyIndexQueryContract.MaximumPresentationBytes - bytes)
                { rows.Add(new(item.Path, item.Match, item.Coverage, item.MatchCount, CountConfirmed(item), reason)); bytes += charge; }
            }
            job = job with { Processed = processed, Matches = matches, Issues = issues, Undetermined = unknown, LastSequence = processed };
            return new(processed, job);
        }
    }
    internal BodyIndexQueryResult Snapshot(string requestId, BodyIndexQueryGeneration[] indexes)
    {
        lock (gate)
        {
            EnsureOpen();
            var current = job ?? throw new InvalidOperationException("输入预查尚未开始。");
            if (current.Status is not (JobStatus.Completed or JobStatus.CompletedWithIssues))
                throw new InvalidOperationException("输入预查尚未完整结束。");
            return new(requestId, indexes.ToArray(), DateTimeOffset.UtcNow, current.Processed, current.Matches, current.Issues,
                current.Undetermined, rows.OrderBy(row => row.Path, StringComparer.Ordinal).ToArray(), eligible > rows.Count);
        }
    }
    public HistoryPage QueryHistory(HistoryRequest request, CancellationToken cancellationToken = default) => throw Unsupported();
    public void PrepareRecovery(string jobId, CancellationToken cancellationToken = default) => throw Unsupported();
    public ResultPage Query(PageRequest request, CancellationToken cancellationToken = default) => throw Unsupported();
    public ResultItem? GetItem(string jobId, string itemId, long? sequence = null) => throw Unsupported();
    public RuleSet[] GetRules() => [];
    public void SaveRules(IReadOnlyList<RuleSet> rules) => throw Unsupported();
    public void Dispose() { lock (gate) { disposed = true; rows.Clear(); itemIds.Clear(); job = null; } }
    private void RequireJob(string id) { EnsureOpen(); if (job?.Id != id) throw new ArgumentException("预查任务身份不一致。"); }
    private void EnsureOpen() { if (disposed) throw new ObjectDisposedException(nameof(BodyIndexQueryMemoryStore)); }
    private static bool CountConfirmed(ResultItem item) => item.CountComplete && !item.ChangedDuringRead &&
        item.RuleResults.All(rule => rule.CountComplete) &&
        !(item.MatchCount > 0 && item.Provider == "document:segments-v1" &&
          item.Extension is (".xlsx" or ".xlsm" or ".xltx" or ".xltm" or ".xls" or ".xlt" or ".ods") &&
          item.ScanLayoutIdentity?.StartsWith("v2:", StringComparison.Ordinal) != true);
    private static NotSupportedException Unsupported() => new("临时输入预查不提供历史、恢复、修改或正式结果接口。");
    private static string? Short(string? value)
    {
        if (value is null) return null;
        var count = Math.Min(240, value.Length);
        if (count > 0 && char.IsHighSurrogate(value[count - 1])) count--;
        return value[..count];
    }
}

