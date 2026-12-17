using System.Threading.Channels;
using Search.Contracts;

namespace Search.Application;

internal sealed class ScanBufferBudgets
{
    internal ScanBufferBudgets(ScanPerformanceMode mode)
    {
        var limits = mode switch
        {
            ScanPerformanceMode.LowResource => (Candidates: 4, Results: 4),
            ScanPerformanceMode.Balanced => (Candidates: 8, Results: 16),
            ScanPerformanceMode.HighThroughput => (Candidates: 16, Results: 32),
            _ => throw new ArgumentOutOfRangeException(nameof(mode))
        };
        Candidates = new ByteBudget(limits.Candidates * 1024L * 1024);
        Results = new ByteBudget(limits.Results * 1024L * 1024);
    }

    internal ByteBudget Candidates { get; }
    internal ByteBudget Results { get; }
}

public sealed partial class JobCoordinator
{
    internal ScanBufferBudgets? ActiveBuffers
    {
        get { lock (gate) return active?.Buffers; }
    }

    private readonly record struct BufferedItem<T>(T Value, ByteBudget.Lease Lease, IDisposable? Admission = null,
        bool IsCompletionMarker = false, ArchiveRecoveryProof? ArchiveProof = null, bool IgnorePassProgress = false,
        MailRecoveryProof? MailProof = null) : IDisposable
    {
        public void Dispose() { try { Lease.Dispose(); } finally { Admission?.Dispose(); } }
    }

    private static void DrainBuffers<T>(ChannelReader<BufferedItem<T>> reader)
    {
        while (reader.TryRead(out var item)) item.Dispose();
    }

    private static Task CancelResultSaving(Run run) => run.CancelSaving();
}
