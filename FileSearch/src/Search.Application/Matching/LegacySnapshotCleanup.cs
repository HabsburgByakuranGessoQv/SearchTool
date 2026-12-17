using Search.Contracts;

namespace Search.Application;

public sealed class LegacySnapshotCleanupException(Exception inner) : IOException(LegacySnapshotCleanup.Warning, inner) { }

// The mutable frame belongs to one asynchronous scan, including its nested replay calls.
internal sealed class LegacySnapshotCleanup : IDisposable
{
    internal const string Warning = LegacyRowCounting.SnapshotCleanupWarning;
    internal const string ReadWarning = "读取资源未能确认关闭，请检查后重试。";
    internal const string UnknownWarning = "清理状态暂无法确认，请检查后重试。";
    internal const string FailureKey = "FileSearch.LegacySnapshotCleanupFailed";
    private static readonly AsyncLocal<LegacySnapshotCleanup?> Current = new();
    private readonly LegacySnapshotCleanup? parent;
    private int failed, disposed;

    private LegacySnapshotCleanup()
    {
        parent = Current.Value;
        Current.Value = this;
    }

    internal static LegacySnapshotCleanup Observe() => new();
    internal bool Failed => Volatile.Read(ref failed) != 0;
    internal string? AddToReason(string? reason) => !Failed || reason?.Contains(Warning, StringComparison.Ordinal) == true
        ? reason : string.IsNullOrWhiteSpace(reason) ? Warning : reason + " " + Warning;
    internal string? AddToScanReason(string? reason, bool sourceChanged, bool deferred) => !Failed || deferred
        ? reason : sourceChanged ? ResultItem.ChangedDuringReadWithCleanupReason : AddToReason(reason);
    internal void AttachTo(Exception error)
    {
        if (Failed) MarkFailure(error);
    }
    internal static void MarkFailure(Exception error) => error.Data[FailureKey] = true;
    internal static void AttachFailure(Exception error, Exception cleanup)
    {
        Report();
        MarkFailure(error);
        error.Data["LegacySnapshotCleanup"] = cleanup;
    }
    internal static void AttachPriorFailure(Exception error, Exception prior)
    {
        if (!ReferenceEquals(error, prior) && HasUnconfirmedCleanup(prior))
            error.Data["LegacyMetadataReadFailure"] = prior;
    }
    [Flags]
    private enum CleanupKind { None = 0, Snapshot = 1, Read = 2, Unknown = 4 }

    internal static bool HasUnconfirmedCleanup(Exception error) => Inspect(error) != CleanupKind.None;

    private static CleanupKind Inspect(Exception error)
    {
        var pending = new Stack<Exception>();
        var seen = new HashSet<Exception>(ReferenceEqualityComparer.Instance);
        var found = CleanupKind.None;
        pending.Push(error);
        bool Queue(Exception? child)
        {
            if (child is null || seen.Contains(child)) return true;
            if (pending.Count + seen.Count >= 64) return false;
            pending.Push(child); return true;
        }
        while (pending.TryPop(out var current))
        {
            if (!seen.Add(current)) continue;
            if (seen.Count > 64) return found | CleanupKind.Unknown;
            if (current is LegacySnapshotCleanupException || current.Data[FailureKey] is true) found |= CleanupKind.Snapshot;
            if (current.Data.Contains("ReadCleanupFailure") || current.GetType().Name.Contains("ReadCleanup", StringComparison.Ordinal))
                found |= CleanupKind.Read;
            if (!Queue(current.Data["ReadCleanupFailure"] as Exception) ||
                !Queue(current.Data["LegacySnapshotCleanup"] as Exception) ||
                !Queue(current.Data["LegacyMetadataReadFailure"] as Exception) ||
                !Queue(current.Data["LegacyReplayCleanup"] as Exception) ||
                !Queue(current.Data["LegacyRangeCleanupFailure"] as Exception)) return found | CleanupKind.Unknown;
            if (current is AggregateException aggregate)
                foreach (var child in aggregate.InnerExceptions)
                {
                    if (!Queue(child)) return found | CleanupKind.Unknown;
                }
            else if (!Queue(current.InnerException)) return found | CleanupKind.Unknown;
        }
        return found;
    }
    internal static string AddToFailureReason(string reason, Exception error)
    {
        var found = Inspect(error);
        if ((found & CleanupKind.Snapshot) != 0 && !reason.Contains(Warning, StringComparison.Ordinal)) reason += " " + Warning;
        // These exact reasons are persisted as source-change identities.
        if (reason is ResultItem.ChangedDuringReadReason or ResultItem.ChangedDuringReadWithCleanupReason) return reason;
        if ((found & CleanupKind.Read) != 0 && !reason.Contains(ReadWarning, StringComparison.Ordinal)) reason += " " + ReadWarning;
        if ((found & CleanupKind.Unknown) != 0 && !reason.Contains(UnknownWarning, StringComparison.Ordinal)) reason += " " + UnknownWarning;
        return reason;
    }
    internal static bool Report()
    {
        var current = Current.Value;
        if (current is null || Volatile.Read(ref current.disposed) != 0) return false;
        Interlocked.Exchange(ref current.failed, 1);
        return true;
    }
    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) == 0 && ReferenceEquals(Current.Value, this))
            Current.Value = parent;
    }
}
