namespace Search.Application;

// Stores positions only. A source must be confirmed before any merged result is consumed.
internal sealed class LegacyPositionUnion : IDisposable
{
    private const int RecordSize = sizeof(long) + sizeof(int) + sizeof(ulong);
    private readonly Source[] sources;
    private readonly Func<Stream> openScratch;
    private readonly long maximumBytes;
    private readonly ulong allowedRoots;
    private long bytes;
    private bool failed, merged, disposed;
    private LegacySharedReplay? sharedSource;
    internal ulong AllowedRoots => allowedRoots;

    private sealed class Source
    {
        internal Stream? Stream;
        internal BinaryWriter? Writer;
        internal (long Offset, int Length)? Previous;
        internal long Count;
        internal bool Confirmed;
        internal LegacySharedReplay? Identity;
    }

    internal LegacyPositionUnion(int sourceCount, int rootCount, Func<Stream>? openScratch = null,
        long maximumBytes = 512L * 1024 * 1024)
    {
        if (sourceCount is < 1 or > 64) throw new ArgumentOutOfRangeException(nameof(sourceCount));
        if (rootCount is < 1 or > 64) throw new ArgumentOutOfRangeException(nameof(rootCount));
        if (maximumBytes < RecordSize) throw new ArgumentOutOfRangeException(nameof(maximumBytes));
        sources = Enumerable.Range(0, sourceCount).Select(_ => new Source()).ToArray();
        allowedRoots = rootCount == 64 ? ulong.MaxValue : (1UL << rootCount) - 1;
        this.openScratch = openScratch ?? LineEvidenceScratch.Open;
        this.maximumBytes = maximumBytes;
    }

    internal void Add(int sourceIndex, long offset, int length, ulong roots, CancellationToken token = default)
    {
        EnsureWritable();
        if (token.IsCancellationRequested) { failed = true; token.ThrowIfCancellationRequested(); }
        var source = Get(sourceIndex);
        if (source.Confirmed || offset < 0 || length <= 0 || offset > long.MaxValue - length || roots == 0 ||
            (roots & ~allowedRoots) != 0 || source.Previous is { } previous &&
            (offset < previous.Offset || offset == previous.Offset && length <= previous.Length))
        { failed = true; throw new InvalidDataException("匹配位置或顺序无法确认。"); }
        if (bytes > maximumBytes - RecordSize) { failed = true; throw new IOException("匹配位置临时空间不足。"); }
        try
        {
            if (source.Stream is null)
            {
                source.Stream = openScratch() ?? throw new IOException("无法创建匹配位置临时文件。");
                if (!source.Stream.CanRead || !source.Stream.CanWrite || !source.Stream.CanSeek ||
                    source.Stream.Length != 0 || source.Stream.Position != 0)
                    throw new IOException("匹配位置临时文件无效。");
                source.Writer = new BinaryWriter(source.Stream, System.Text.Encoding.UTF8, leaveOpen: true);
            }
            source.Writer!.Write(offset); source.Writer.Write(length); source.Writer.Write(roots);
            source.Previous = (offset, length); source.Count = checked(source.Count + 1); bytes += RecordSize;
        }
        catch { failed = true; throw; }
    }

    internal void Confirm(int sourceIndex, bool sourceComplete, long? expectedCount = null)
    {
        EnsureWritable();
        var source = Get(sourceIndex);
        if (source.Confirmed) throw new InvalidOperationException("匹配来源已确认。");
        if (!sourceComplete) { failed = true; return; }
        if (expectedCount is < 0 || expectedCount is { } count && count != source.Count)
        { failed = true; throw new InvalidDataException("匹配位置数量无法确认。"); }
        try
        {
            source.Writer?.Flush();
            if (source.Stream is { } stream && stream.Length != checked(source.Count * RecordSize))
                throw new InvalidDataException("匹配位置临时文件不完整。");
            source.Confirmed = true;
        }
        catch { failed = true; throw; }
    }

    internal void Invalidate() { if (!disposed) failed = true; }

    internal void BindSource(int sourceIndex, LegacySharedReplay source)
    {
        ArgumentNullException.ThrowIfNull(source);
        EnsureWritable();
        var entry = Get(sourceIndex);
        if (entry.Confirmed) { failed = true; throw new InvalidOperationException("匹配来源已确认。"); }
        if (sharedSource is not null && !ReferenceEquals(sharedSource, source))
        { failed = true; throw new InvalidDataException("匹配来源不一致。"); }
        sharedSource = source;
        entry.Identity = source;
    }

    internal void RequireSource(LegacySharedReplay source)
    {
        ArgumentNullException.ThrowIfNull(source);
        EnsureWritable();
        if (!ReferenceEquals(sharedSource, source) || sources.Any(entry => !ReferenceEquals(entry.Identity, source)))
        { failed = true; throw new InvalidDataException("匹配来源无法确认。"); }
    }

    // The consumer must discard callbacks if merging fails or is cancelled.
    internal long Merge(Action<long, int, ulong> observe, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(observe);
        EnsureWritable(); token.ThrowIfCancellationRequested();
        if (sources.Any(source => !source.Confirmed)) throw new InvalidOperationException("匹配来源尚未全部确认。");
        merged = true;
        var queue = new PriorityQueue<(int Index, long Offset, int Length, ulong Roots), (long Offset, int Length)>();
        var readers = new BinaryReader?[sources.Length];
        var previous = new (long Offset, int Length)?[sources.Length];
        var readCounts = new long[sources.Length];
        try
        {
            for (var index = 0; index < sources.Length; index++)
            {
                if (sources[index].Stream is not { } stream) continue;
                stream.Position = 0;
                readers[index] = new BinaryReader(stream, System.Text.Encoding.UTF8, leaveOpen: true);
                ReadNext(index);
            }
            long count = 0;
            while (queue.TryDequeue(out var item, out _))
            {
                token.ThrowIfCancellationRequested();
                var roots = item.Roots;
                ReadNext(item.Index);
                while (queue.TryPeek(out var next, out _) && next.Offset == item.Offset && next.Length == item.Length)
                {
                    queue.Dequeue(); roots |= next.Roots; ReadNext(next.Index);
                }
                observe(item.Offset, item.Length, roots);
                count = checked(count + 1);
            }
            token.ThrowIfCancellationRequested();
            return count;
        }
        catch { failed = true; throw; }
        finally { foreach (var reader in readers) reader?.Dispose(); }

        void ReadNext(int index)
        {
            token.ThrowIfCancellationRequested();
            var stream = sources[index].Stream!;
            if (stream.Position == stream.Length)
            {
                if (readCounts[index] != sources[index].Count) throw new InvalidDataException("匹配位置临时文件不完整。");
                return;
            }
            if (stream.Length - stream.Position < RecordSize) throw new InvalidDataException("匹配位置临时文件不完整。");
            var offset = readers[index]!.ReadInt64(); var length = readers[index]!.ReadInt32(); var roots = readers[index]!.ReadUInt64();
            if (offset < 0 || length <= 0 || offset > long.MaxValue - length || roots == 0 || (roots & ~allowedRoots) != 0 ||
                previous[index] is { } prior && (offset < prior.Offset || offset == prior.Offset && length <= prior.Length))
                throw new InvalidDataException("匹配位置临时文件无效。");
            previous[index] = (offset, length);
            if (++readCounts[index] > sources[index].Count) throw new InvalidDataException("匹配位置临时文件不完整。");
            queue.Enqueue((index, offset, length, roots), (offset, length));
        }
    }

    private Source Get(int index) => index >= 0 && index < sources.Length ? sources[index] : throw new ArgumentOutOfRangeException(nameof(index));
    private void EnsureWritable()
    {
        if (disposed) throw new ObjectDisposedException(nameof(LegacyPositionUnion));
        if (failed || merged) throw new InvalidOperationException("匹配位置已结束或无法确认。");
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        List<Exception>? errors = null;
        foreach (var source in sources)
        {
            try { source.Writer?.Dispose(); }
            catch (Exception error) { (errors ??= []).Add(error); }
            try { source.Stream?.Dispose(); }
            catch (Exception error) { (errors ??= []).Add(error); }
        }
        if (errors is not null) throw new AggregateException("匹配位置临时文件清理失败。", errors);
    }
}
