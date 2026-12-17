using Search.Contracts;

namespace Search.Application;

internal readonly record struct LegacyTermPosition(long Offset, int Length, int Slot, ulong Roots);

// Sorts provisional term positions without retaining source text in scratch files.
internal sealed class LegacyTermSpool : IDisposable
{
    private const int RecordSize = sizeof(long) + sizeof(int) + sizeof(int) + sizeof(ulong);
    private const int ChunkRecords = 262144;
    private readonly List<LegacyTermPosition> pending = [];
    private readonly List<Stream> runs = [];
    private readonly bool[] confirmed;
    private readonly LegacySharedReplay?[] identities;
    private readonly Func<Stream> openScratch;
    private readonly long maximumBytes;
    private readonly ulong allowedRoots;
    private LegacySharedReplay? source;
    private long count;
    private bool failed, read, disposed;

    internal LegacyTermSpool(int sourceCount, int rootCount, Func<Stream>? openScratch = null,
        long maximumBytes = ReportTermEvidenceContract.MaximumBytes)
    {
        if (sourceCount is < 1 or > 64 || rootCount is < 1 or > 64) throw new ArgumentOutOfRangeException();
        if (maximumBytes < RecordSize || maximumBytes > ReportTermEvidenceContract.MaximumBytes) throw new ArgumentOutOfRangeException(nameof(maximumBytes));
        confirmed = new bool[sourceCount]; identities = new LegacySharedReplay?[sourceCount];
        allowedRoots = rootCount == 64 ? ulong.MaxValue : (1UL << rootCount) - 1;
        this.openScratch = openScratch ?? LineEvidenceScratch.Open;
        this.maximumBytes = maximumBytes;
    }

    internal void BindSource(int index, LegacySharedReplay value)
    {
        EnsureOpen(); ArgumentNullException.ThrowIfNull(value); ValidateIndex(index);
        if (confirmed[index] || source is not null && !ReferenceEquals(source, value))
        { failed = true; throw new InvalidDataException("关键词来源不一致。"); }
        source = value; identities[index] = value;
    }

    internal void Add(int index, long offset, int length, int slot, ulong roots, CancellationToken token)
    {
        EnsureOpen(); ValidateIndex(index);
        try
        {
            token.ThrowIfCancellationRequested();
            if (confirmed[index] || identities[index] is null || offset < 0 || length is < 1 or > 32768 ||
                offset > long.MaxValue - length || offset > identities[index]!.CharacterCount - length ||
                slot is < 0 or >= ReportTermEvidenceContract.MaximumTerms ||
                roots == 0 || (roots & ~allowedRoots) != 0) throw new InvalidDataException("关键词位置无法确认。");
            if (count >= maximumBytes / RecordSize) throw new IOException("关键词位置暂存超过容量。");
            pending.Add(new(offset, length, slot, roots)); count++;
            if (pending.Count == ChunkRecords) Spill(token);
        }
        catch { failed = true; throw; }
    }

    internal void Confirm(int index, bool complete)
    {
        EnsureOpen(); ValidateIndex(index);
        if (confirmed[index] || identities[index] is null || !complete)
        { failed = true; if (complete) throw new InvalidDataException("关键词来源无法确认。"); return; }
        confirmed[index] = true;
    }

    internal void Invalidate() { if (!disposed) failed = true; }

    // The caller must discard emitted records if enumeration is incomplete or fails.
    internal IEnumerable<LegacyTermPosition> ReadSorted(LegacySharedReplay expected, CancellationToken token)
    {
        EnsureOpen(); ArgumentNullException.ThrowIfNull(expected);
        if (!ReferenceEquals(source, expected) || confirmed.Any(value => !value) || identities.Any(value => !ReferenceEquals(value, expected)))
        { failed = true; throw new InvalidDataException("关键词来源尚未全部确认。"); }
        read = true;
        try { Spill(token); }
        catch { failed = true; throw; }
        return Merge(token);
    }

    private void Spill(CancellationToken token)
    {
        if (pending.Count == 0) return;
        token.ThrowIfCancellationRequested();
        if (runs.Count >= 128) throw new IOException("关键词暂存分段超过容量。");
        pending.Sort(Compare);
        token.ThrowIfCancellationRequested();
        var stream = openScratch() ?? throw new IOException("无法创建关键词暂存。");
        runs.Add(stream);
        token.ThrowIfCancellationRequested();
        if (!stream.CanRead || !stream.CanWrite || !stream.CanSeek || stream.Length != 0 || stream.Position != 0)
            throw new IOException("关键词暂存位置无效。");
        using var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true);
        foreach (var item in pending)
        {
            token.ThrowIfCancellationRequested();
            writer.Write(item.Offset); writer.Write(item.Length); writer.Write(item.Slot); writer.Write(item.Roots);
        }
        writer.Flush(); pending.Clear();
    }

    private IEnumerable<LegacyTermPosition> Merge(CancellationToken token)
    {
        var readers = new List<BinaryReader>();
        var previousByRun = new LegacyTermPosition?[runs.Count];
        var queue = new PriorityQueue<(int Run, LegacyTermPosition Value), LegacyTermPosition>(Comparer<LegacyTermPosition>.Create(Compare));
        long emitted = 0;
        try
        {
            for (var index = 0; index < runs.Count; index++)
            {
                if (runs[index].Length % RecordSize != 0) throw new InvalidDataException("关键词暂存不完整。");
                runs[index].Position = 0;
                readers.Add(new BinaryReader(runs[index], System.Text.Encoding.UTF8, leaveOpen: true));
                ReadNext(index);
            }
            LegacyTermPosition? current = null;
            while (queue.TryDequeue(out var item, out _))
            {
                token.ThrowIfCancellationRequested();
                emitted++; ReadNext(item.Run);
                if (current is { } old && Compare(old, item.Value) == 0)
                    current = old with { Roots = old.Roots | item.Value.Roots };
                else
                {
                    if (current is { } previous) yield return previous;
                    current = item.Value;
                }
            }
            if (emitted != count) throw new InvalidDataException("关键词暂存数量不一致。");
            token.ThrowIfCancellationRequested();
            if (current is { } final) yield return final;
        }
        finally { foreach (var reader in readers) reader.Dispose(); }

        void ReadNext(int index)
        {
            token.ThrowIfCancellationRequested();
            var stream = runs[index];
            if (stream.Position == stream.Length) return;
            if (stream.Length - stream.Position < RecordSize) throw new InvalidDataException("关键词暂存不完整。");
            var reader = readers[index];
            var value = new LegacyTermPosition(reader.ReadInt64(), reader.ReadInt32(), reader.ReadInt32(), reader.ReadUInt64());
            if (value.Offset < 0 || value.Length is < 1 or > 32768 || value.Offset > long.MaxValue - value.Length ||
                value.Offset > source!.CharacterCount - value.Length ||
                value.Slot is < 0 or >= ReportTermEvidenceContract.MaximumTerms || value.Roots == 0 || (value.Roots & ~allowedRoots) != 0 ||
                previousByRun[index] is { } previous && Compare(previous, value) > 0)
                throw new InvalidDataException("关键词暂存内容无效。");
            previousByRun[index] = value;
            queue.Enqueue((index, value), value);
        }
    }

    private static int Compare(LegacyTermPosition left, LegacyTermPosition right)
    {
        var offset = left.Offset.CompareTo(right.Offset); if (offset != 0) return offset;
        var length = left.Length.CompareTo(right.Length); return length != 0 ? length : left.Slot.CompareTo(right.Slot);
    }

    private void ValidateIndex(int index) { if ((uint)index >= (uint)confirmed.Length) throw new ArgumentOutOfRangeException(nameof(index)); }
    private void EnsureOpen()
    {
        if (disposed) throw new ObjectDisposedException(nameof(LegacyTermSpool));
        if (failed || read) throw new InvalidOperationException("关键词暂存已结束或无法确认。");
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true; pending.Clear();
        List<Exception>? failures = null;
        foreach (var stream in runs)
            try { stream.Dispose(); } catch (Exception error) { (failures ??= []).Add(error); }
        runs.Clear();
        if (failures is not null) throw new AggregateException("关键词暂存清理失败。", failures);
    }
}
