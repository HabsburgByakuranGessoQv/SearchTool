namespace Search.Mcp;

// Bounds raw UTF8 newline frames before SDK accumulation; partial over-budget output ends the connection.
internal sealed class BudgetedMcpStream(Stream inner, bool reading, int limit, Action? failConnection = null,
    CancellationToken sessionToken = default) : Stream
{
    private int lineBytes;
    private bool poisoned;
    private void Poison() { poisoned = true; failConnection?.Invoke(); }
    private void Count(ReadOnlySpan<byte> data)
    {
        if (poisoned) throw new IOException("MCP connection is no longer writable.");
        foreach (var value in data)
        {
            if (value == (byte)'\n') lineBytes = 0;
            else if (++lineBytes > limit) { Poison(); throw new IOException("MCP frame exceeds the local budget."); }
        }
    }
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (poisoned) throw new IOException("MCP connection is no longer readable.");
        using var stopped = CancellationTokenSource.CreateLinkedTokenSource(sessionToken, cancellationToken);
        stopped.Token.ThrowIfCancellationRequested();
        if (buffer.IsEmpty) return 0;
        // Console reads can ignore cancellation; late completion must never touch the caller's buffer.
        var owned = new byte[Math.Min(buffer.Length, limit + 1)];
        try
        {
            var count = await Task.Run(async () => await inner.ReadAsync(owned, stopped.Token).ConfigureAwait(false), stopped.Token)
                .WaitAsync(stopped.Token).ConfigureAwait(false);
            stopped.Token.ThrowIfCancellationRequested();
            Count(owned.AsSpan(0, count));
            owned.AsMemory(0, count).CopyTo(buffer);
            return count;
        }
        catch { Poison(); throw; }
        // shortcut: a native console read may finish only at this single-session adapter process's exit;
        // use native cancellable handles before supporting multiple sessions inside one process.
    }
    public override int Read(byte[] buffer, int offset, int count)
    {
        if (poisoned) throw new IOException("MCP connection is no longer readable.");
        var read = inner.Read(buffer, offset, count); Count(buffer.AsSpan(offset, read)); return read;
    }
    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        Count(buffer.Span);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        // Windows console/pipe streams may block before WriteAsync even returns.
        // Own this bounded chunk until that operation ends; poison prevents reuse after a timeout.
        var owned = buffer.ToArray();
        try { await Task.Run(async () => await inner.WriteAsync(owned, deadline.Token).ConfigureAwait(false))
            .WaitAsync(deadline.Token).ConfigureAwait(false); }
        catch { Poison(); throw; }
    }
    public override void Write(byte[] buffer, int offset, int count) => WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
    public override async Task FlushAsync(CancellationToken token)
    {
        if (poisoned) throw new IOException("MCP connection is no longer writable.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        try { await Task.Run(() => inner.FlushAsync(deadline.Token)).WaitAsync(deadline.Token).ConfigureAwait(false); }
        catch { Poison(); throw; }
    }
    public override void Flush() => FlushAsync(CancellationToken.None).GetAwaiter().GetResult();
    protected override void Dispose(bool disposing) { if (disposing) inner.Dispose(); base.Dispose(disposing); }
    public override bool CanRead => reading;
    public override bool CanWrite => !reading;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}
