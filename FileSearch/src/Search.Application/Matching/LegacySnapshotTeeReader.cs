using System.Security;
using System.Security.Cryptography;
using Search.Engine;

namespace Search.Application;

// Borrows the source; a captured scratch failure leaves consumed characters available to the fallback.
internal sealed class LegacySnapshotTeeReader(TextReader source, LegacyEncryptedSnapshot snapshot) : TextReader, ILegacyTextByteLayoutReader
{
    private LegacyEncryptedSnapshot? pending = snapshot;
    private readonly object gate = new();
    private bool ended, disposed, active;
    internal bool CaptureFailed { get; private set; }
    internal bool CleanupFailed { get; private set; }
    internal Exception? CaptureError { get; private set; }
    internal Exception? CleanupError { get; private set; }
    internal long CharactersRead { get; private set; }
    public LegacyTextByteLayout LegacyByteLayout =>
        (source as ILegacyTextByteLayoutReader)?.LegacyByteLayout ?? LegacyTextByteLayout.None;

    public override async ValueTask<int> ReadAsync(Memory<char> buffer, CancellationToken token = default)
    {
        Enter();
        try
        {
            token.ThrowIfCancellationRequested();
            if (buffer.IsEmpty) return 0;
            var read = await source.ReadAsync(buffer, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested(); ThrowIfDisposed();
            if (read == 0) { ended = true; return 0; }
            CharactersRead = checked(CharactersRead + read);
            if (pending is { } owned)
            {
                try { await owned.AppendAsync(buffer[..read], token).ConfigureAwait(false); }
                catch (Exception error) when (IsScratchFailure(error) && !LegacySnapshotCleanup.HasUnconfirmedCleanup(error))
                { CaptureError = error; DisableCapture(token: token); }
            }
            token.ThrowIfCancellationRequested(); ThrowIfDisposed();
            return read;
        }
        finally { Exit(); }
    }

    public override Task<int> ReadAsync(char[] buffer, int index, int count) => ReadAsync(buffer.AsMemory(index, count)).AsTask();

    internal async Task<LegacyEncryptedSnapshot?> FinishAsync(bool sourceComplete, CancellationToken token)
    {
        Enter();
        try
        {
            if (!ended) throw new InvalidOperationException("正文尚未读取完成。");
            token.ThrowIfCancellationRequested();
            if (!sourceComplete) { DisableCapture(token: token); token.ThrowIfCancellationRequested(); ThrowIfDisposed(); return null; }
            if (pending is not { } owned) { ThrowIfDisposed(); return null; }
            try { await owned.SealAsync(token).ConfigureAwait(false); }
            catch (Exception error) when (IsScratchFailure(error) && !LegacySnapshotCleanup.HasUnconfirmedCleanup(error))
            { CaptureError = error; DisableCapture(token: token); token.ThrowIfCancellationRequested(); ThrowIfDisposed(); return null; }
            token.ThrowIfCancellationRequested();
            lock (gate)
            {
                ThrowIfDisposed();
                pending = null;
                return owned;
            }
        }
        finally { Exit(); }
    }

    private void Enter()
    {
        lock (gate)
        {
            ThrowIfDisposed();
            if (active) throw new InvalidOperationException("正文快照仍在处理，不能同时读取或完成。");
            active = true;
        }
    }

    private void Exit()
    {
        bool cleanup;
        lock (gate) { active = false; cleanup = disposed && pending is not null; }
        if (cleanup) DisableCapture(disposing: true);
    }

    private void ThrowIfDisposed()
    {
        lock (gate) if (disposed) throw new ObjectDisposedException(nameof(LegacySnapshotTeeReader));
    }

    private static bool IsScratchFailure(Exception error) => error is IOException or UnauthorizedAccessException or
        SecurityException or CryptographicException;

    private void DisableCapture(bool disposing = false, CancellationToken token = default)
    {
        LegacyEncryptedSnapshot? owned;
        lock (gate) { CaptureFailed = true; owned = pending; pending = null; }
        try { owned?.Dispose(); }
        catch (Exception error) when (IsScratchFailure(error))
        {
            CleanupFailed = true;
            CleanupError = error;
            var observed = LegacySnapshotCleanup.Report();
            if (!disposing && token.IsCancellationRequested)
            {
                var cancellation = new OperationCanceledException(token);
                LegacySnapshotCleanup.MarkFailure(cancellation);
                cancellation.Data["LegacySnapshotCleanup"] = error;
                if (CaptureError is not null) cancellation.Data["LegacySnapshotWriteFailure"] = CaptureError;
                throw cancellation;
            }
            if (!observed && !disposing)
            {
                var failure = new LegacySnapshotCleanupException(error);
                if (CaptureError is not null) failure.Data["LegacySnapshotWriteFailure"] = CaptureError;
                throw failure;
            }
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            bool cleanup;
            lock (gate) { disposed = true; cleanup = !active && pending is not null; }
            if (cleanup) DisableCapture(disposing: true);
        }
        base.Dispose(disposing);
    }
}
