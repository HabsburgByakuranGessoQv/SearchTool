namespace Search.Infrastructure.Discovery;

/// <summary>Explicitly shared by every file and hash pass in one task; never replenished on failure.</summary>
internal sealed class ReparseReadBudget
{
    private readonly object gate = new();
    private readonly long maximumBytes;
    private readonly int maximumReads;
    private long bytes;
    private int reads;

    internal ReparseReadBudget(long maximumBytes = 1024L * 1024 * 1024, int maximumReads = 65536)
    {
        if (maximumBytes is < 0 or > 16L * 1024 * 1024 * 1024 || maximumReads is < 1 or > 1048576)
            throw new ArgumentOutOfRangeException();
        this.maximumBytes = maximumBytes; this.maximumReads = maximumReads;
    }

    internal void Charge(int count, CancellationToken token)
    {
        if (count is < 0 or > 65536) throw new ArgumentOutOfRangeException(nameof(count));
        lock (gate)
        {
            token.ThrowIfCancellationRequested();
            if (reads >= maximumReads || count > maximumBytes - bytes)
                throw new IOException("链接读取总预算已用尽；不能作为完整读取或无命中。");
            reads++; bytes += count;
        }
    }
}
