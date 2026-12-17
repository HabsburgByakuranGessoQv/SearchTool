using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using SharedLeaseDraft;

namespace Search.Infrastructure.Discovery;

/// <summary>Private process/channel lifetime. No production search entry or historical authorization.</summary>
internal sealed class ReparseWorkerConnection : IAsyncDisposable
{
    private static readonly SemaphoreSlim Slots = new(4, 4);
    private static readonly ConcurrentDictionary<ReparseWorkerConnection, byte> Retained = new();
    private readonly object gate = new();
    private readonly ReparseWorkerGuard guard;
    private readonly NamedPipeServerStream pipe;
    private readonly CancellationTokenSource deadline;
    private readonly SemaphoreSlim exchanges = new(1, 1);
    private readonly TaskCompletionSource initialized = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task<bool>? cleanup;
    private bool slotReleased;
    private SharedReaderLease.BorrowedLease? unreturnedBorrow;
    internal string Session { get; } = Guid.NewGuid().ToString("N");
    internal static int RetainedCount => Retained.Count;
    internal Exception? CleanupFailure { get; private set; }

    private ReparseWorkerConnection(ReparseWorkerGuard guard, NamedPipeServerStream pipe, TimeSpan timeout, CancellationToken token)
    {
        this.guard = guard; this.pipe = pipe;
        deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(timeout);
        _ = WatchDeadlineAsync();
    }

    internal static async Task<ReparseWorkerConnection> StartAsync(SharedReaderLease trustedAssets, TimeSpan timeout, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(trustedAssets);
        if (timeout <= TimeSpan.Zero || timeout > TimeSpan.FromMinutes(2)) throw new ArgumentOutOfRangeException(nameof(timeout));
        if (!await Slots.WaitAsync(0, token).ConfigureAwait(false)) throw new IOException("链接读取组件已满或正在等待旧进程退出。");
        ReparseWorkerGuard? guard = null; NamedPipeServerStream? pipe = null; ReparseWorkerConnection? connection = null;
        SharedReaderLease.BorrowedLease? borrow = null;
        try
        {
            guard = new ReparseWorkerGuard();
            var pipeToken = Guid.NewGuid().ToString("N");
            pipe = ReparseWorkerPipe.Create(pipeToken);
            connection = new(guard, pipe, timeout, token);
            borrow = await trustedAssets.BorrowAsync(connection.deadline.Token).ConfigureAwait(false);
            connection.deadline.Token.ThrowIfCancellationRequested();
            guard.StartSuspended(borrow, pipeToken, connection.Session);
            connection.deadline.Token.ThrowIfCancellationRequested();
            guard.ResumeOwned();
            await connection.AcceptAsync().ConfigureAwait(false);
            connection.deadline.Token.ThrowIfCancellationRequested();
            connection.initialized.TrySetResult();
            return connection;
        }
        catch (Exception failure)
        {
            Exception? releaseFailure = null;
            try { if (borrow is not null && (guard is null || !guard.OwnsAssets(borrow))) borrow.Dispose(); }
            catch (Exception error) { releaseFailure = error; if (connection is not null) connection.unreturnedBorrow = borrow; }
            if (connection is not null)
            {
                connection.initialized.TrySetResult();
                if (!await connection.BeginCleanup().ConfigureAwait(false))
                    releaseFailure = new IOException("链接读取启动失败，旧进程/资产释放尚未确认。", connection.CleanupFailure);
            }
            else
            {
                pipe?.Dispose();
                if (guard is null || guard.TryRelease()) Slots.Release();
            }
            if (releaseFailure is not null) throw new AggregateException(failure, releaseFailure);
            throw;
        }
    }

    private async Task AcceptAsync()
    {
        var token = deadline.Token;
        await pipe.WaitForConnectionAsync(token).ConfigureAwait(false);
        guard.VerifyAssigned();
        if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var peer) || peer != guard.ProcessId || peer == 0)
            throw new IOException("链接读取通道不属于本次自有工作进程。");
        var prefix = new byte[4]; await pipe.ReadExactlyAsync(prefix, token).ConfigureAwait(false);
        var length = BinaryPrimitives.ReadInt32LittleEndian(prefix);
        if (length is < 2 or > 1024) throw ReparseWorkerFrames.Invalid();
        var bytes = new byte[length]; await pipe.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
        ReparseWorkerPipe.ValidateReady(bytes, Session);
        guard.VerifyAssigned();
    }

    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint processId);

    // The subsequent strict client owns message meaning. This boundary owns cancellation and process lifetime.
    internal async Task<T> ExchangeAsync<T>(Func<Stream, CancellationToken, Task<T>> exchange)
    {
        ArgumentNullException.ThrowIfNull(exchange);
        var token = deadline.Token;
        await exchanges.WaitAsync(token).ConfigureAwait(false);
        try
        {
            lock (gate) if (cleanup is not null) throw new IOException("链接读取会话已结束。");
            token.ThrowIfCancellationRequested(); guard.VerifyAssigned();
            var result = await exchange(pipe, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return result;
        }
        catch
        {
            _ = BeginCleanup();
            throw;
        }
        finally { exchanges.Release(); }
    }

    internal async Task ConfirmClosedAsync()
    {
        deadline.Token.ThrowIfCancellationRequested();
        if (!await guard.WaitForNativeExitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false) || !guard.ExitedSuccessfully)
        { _ = BeginCleanup(); throw new IOException("链接读取组件尚未正常退出，不能发布完整结果。"); }
        if (!await BeginCleanup().ConfigureAwait(false)) throw new IOException("链接读取资源释放尚未确认。", CleanupFailure);
    }

    private async Task WatchDeadlineAsync()
    {
        try { await Task.Delay(Timeout.InfiniteTimeSpan, deadline.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        await BeginCleanup().ConfigureAwait(false);
    }

    private Task<bool> BeginCleanup()
    {
        lock (gate) return cleanup ??= Task.Run(CleanupAsync);
    }

    private async Task<bool> CleanupAsync()
    {
        try
        {
            await deadline.CancelAsync().ConfigureAwait(false);
            await initialized.Task.ConfigureAwait(false);
            pipe.Dispose();
            if (await guard.StopAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false) && ReturnUnadopted() && guard.TryRelease())
            { FinishRelease(); return true; }
        }
        catch (Exception error) { CleanupFailure = error; }
        Retained.TryAdd(this, 0);
        _ = ReapAsync();
        return false;
    }

    private async Task ReapAsync()
    {
        // Remains strongly owned with its slot and assets, even if the original caller stops waiting.
        while (true)
        {
            await Task.Delay(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            try
            {
                pipe.Dispose();
                if (!await guard.StopAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false) || !ReturnUnadopted() || !guard.TryRelease()) continue;
                FinishRelease(); Retained.TryRemove(this, out _); return;
            }
            catch (Exception error) { CleanupFailure = error; }
        }
    }

    private bool ReturnUnadopted()
    {
        unreturnedBorrow?.Dispose(); unreturnedBorrow = null; return true;
    }

    private void FinishRelease()
    {
        lock (gate)
        {
            if (slotReleased) return;
            slotReleased = true; deadline.Dispose(); Slots.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (!await BeginCleanup().ConfigureAwait(false))
            throw new IOException("链接读取进程或资产尚未释放，已保留监督。", CleanupFailure);
    }
}
