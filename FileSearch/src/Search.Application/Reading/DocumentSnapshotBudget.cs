namespace Search.Application;

// A host must share one budget across every owner slot. This is a logical reservation,
// not a claim about CLR, parser, WPF or whole-process memory.
internal sealed class DocumentSnapshotBudget(long capacityBytes)
{
    private readonly object gate = new();
    private long reserved;
    internal long ReservedBytes { get { lock (gate) return reserved; } }
    internal Reservation? TryReserve(long bytes)
    {
        if (capacityBytes <= 0 || bytes <= 0 || bytes > capacityBytes) return null;
        lock (gate)
        {
            if (reserved > capacityBytes - bytes) return null;
            reserved += bytes;
            return new Reservation(this, bytes);
        }
    }
    private void Release(long bytes) { lock (gate) { if (bytes > reserved) throw new InvalidOperationException("Snapshot reservation underflow."); reserved -= bytes; } }
    internal sealed class Reservation(DocumentSnapshotBudget budget, long bytes) : IDisposable
    {
        private DocumentSnapshotBudget? owner = budget;
        public void Dispose() => Interlocked.Exchange(ref owner, null)?.Release(bytes);
    }
}