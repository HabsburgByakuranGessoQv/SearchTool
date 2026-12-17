using Search.Application;
using Search.Contracts;

namespace Search.Infrastructure.Discovery;

public sealed partial class LinkedSourceRuntime
{
    private sealed record PendingStart(ScanRequest Request, string Digest, string[] ApprovedRoots, long Timestamp)
    {
        internal bool Ready { get; set; }
    }
    private readonly Dictionary<string, PendingStart> pendingStarts = new(StringComparer.Ordinal);

    // The future UI must display the exact resolved request and roots before this explicit action.
    // No service creates this approval from a saved job, a receipt or request contents alone.
    internal void ApproveStart(string commandId, ScanRequest request, IReadOnlyList<string> explicitlyApprovedRoots,
        Func<string, StartReceipt> readReceipt)
    {
        ArgumentNullException.ThrowIfNull(explicitlyApprovedRoots);
        ArgumentNullException.ThrowIfNull(readReceipt);
        StartControlContract.ValidateKey(commandId);
        LinkedScanSelectionContract.RequireAvailable(request);
        var prepared = LinkedScanPreparation.Freeze(request, request.LinkedScan!).CopyRequest();
        var roots = explicitlyApprovedRoots.ToArray();
        if (!prepared.LinkedScan!.ScopeRoots.SequenceEqual(roots, StringComparer.Ordinal))
            throw new UnauthorizedAccessException("启动批准必须逐项覆盖此次冻结范围。");
        var approval = new PendingStart(prepared, ReparseAuthorizationRegistry.Digest(prepared), roots,
            System.Diagnostics.Stopwatch.GetTimestamp());
        RegisterPendingStart(commandId, approval, readReceipt);
    }

    private void RegisterPendingStart(string commandId, PendingStart approval, Func<string, StartReceipt> readReceipt)
    {
        lock (gate)
        {
            foreach (var expired in pendingStarts.Where(pair => System.Diagnostics.Stopwatch.GetElapsedTime(pair.Value.Timestamp) >
                TimeSpan.FromMinutes(5)).Select(pair => pair.Key).ToArray()) pendingStarts.Remove(expired);
            if (closing || pendingStarts.ContainsKey(commandId) || pendingStarts.Count >= 16)
                throw new IOException("启动批准已存在、达到上限或Host正在关闭。");
            pendingStarts.Add(commandId, approval);
        }
        try
        {
            var receipt = StartControlContract.Validate(readReceipt(commandId), commandId);
            if (receipt.State != StartReceiptState.Unknown)
                throw new IOException("此次启动已开始、取消或受理，请重新确认。");
            lock (gate)
            {
                if (closing || !pendingStarts.TryGetValue(commandId, out var current) || !ReferenceEquals(current, approval))
                    throw new IOException("此次启动批准已撤销，请重新确认。");
                approval.Ready = true;
            }
        }
        catch
        {
            lock (gate)
                if (pendingStarts.TryGetValue(commandId, out var current) && ReferenceEquals(current, approval))
                    pendingStarts.Remove(commandId);
            throw;
        }
    }

    public bool RevokePendingStart(string commandId)
    {
        StartControlContract.ValidateKey(commandId);
        lock (gate) return pendingStarts.Remove(commandId);
    }

    public ILinkedStartAdmission PrepareStart(JobInfo candidate)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        LinkedScanSelectionContract.RequireAvailable(candidate.Request);
        var digest = ReparseAuthorizationRegistry.Digest(candidate.Request);
        lock (gate)
        {
            if (closing || !pendingStarts.TryGetValue(candidate.CommandId, out var pending) || !pending.Ready || pending.Digest != digest)
                throw new UnauthorizedAccessException("没有与此次命令和冻结条件一致的启动前批准。");
            pendingStarts.Remove(candidate.CommandId); // One shot, including failed/unknown persistence outcomes.
            if (System.Diagnostics.Stopwatch.GetElapsedTime(pending.Timestamp) > TimeSpan.FromMinutes(5))
                throw new UnauthorizedAccessException("启动批准已过期，请重新核对范围。");
            authorizations.Grant(candidate.Id, candidate.Request, pending.ApprovedRoots);
            return new StartAdmission(this, candidate.Id);
        }
    }

    public void Retire(string jobId) => authorizations.Revoke(jobId);

    private sealed class StartAdmission(LinkedSourceRuntime owner, string jobId) : ILinkedStartAdmission
    {
        private bool committed, disposed;
        public void Commit()
        {
            if (disposed) throw new ObjectDisposedException(nameof(StartAdmission));
            committed = true;
        }
        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            if (!committed) owner.Revoke(jobId);
        }
    }
}
