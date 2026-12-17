using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using Search.Contracts;

namespace Search.Client;

// Internal client for the dormant control protocol. Pinning the initial server
// process prevents accidental replacement, but does not authenticate its image.
[SupportedOSPlatform("windows")]
internal sealed class McpControlSession : IAsyncDisposable
{
    private readonly object gate = new();
    private readonly NamedPipeClientStream pipe;
    private readonly Process peer;
    private readonly uint peerId;
    private readonly byte[] secret;
    private bool approved, closed;
    private int approvalStarted;
    private Task? monitor;
    private Task? disposal;
    private readonly CancellationTokenSource monitoring = new();
    private readonly TaskCompletionSource ended = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private McpControlSession(NamedPipeClientStream pipe, Process peer, uint peerId, Guid sessionId, byte[] secret)
    { this.pipe = pipe; this.peer = peer; this.peerId = peerId; SessionId = sessionId; this.secret = secret; }

    internal Guid SessionId { get; }
    internal Task Ended => ended.Task;

    internal static async Task<McpControlSession> OpenAsync(string pipeName, string connectionId, CancellationToken token)
    {
        if (!McpIdentity.IsValid(connectionId)) throw new ArgumentException("AI 连接标识无效。", nameof(connectionId));
        var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        Process? peer = null;
        var record = new byte[49];
        byte[]? secret = null;
        try
        {
            await pipe.ConnectAsync(3000, token).ConfigureAwait(false);
            if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var id) || id == 0) throw new IOException("无法确认扫描组件。");
            peer = Process.GetProcessById(checked((int)id));
            VerifyPeer(pipe, peer, id);
            await Frames.WriteAsync(pipe, new RpcRequest("mcpOpenSession", Guid.NewGuid().ToString("N"),
                JsonSerializer.SerializeToElement(new McpCapabilitiesRequest(connectionId), Protocol.Json)), token).ConfigureAwait(false);
            await pipe.ReadExactlyAsync(record, token).ConfigureAwait(false);
            VerifyPeer(pipe, peer, id);
            var session = new Guid(record.AsSpan(1, 16));
            if (record[0] != 1 || session == Guid.Empty) throw new InvalidDataException("AI 会话无法确认。");
            secret = record.AsSpan(17, 32).ToArray();
            var result = new McpControlSession(pipe, peer, id, session, secret);
            peer = null; secret = null;
            return result;
        }
        catch
        {
            if (secret is not null) CryptographicOperations.ZeroMemory(secret);
            peer?.Dispose();
            await pipe.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        finally { CryptographicOperations.ZeroMemory(record); }
    }

    internal async Task WaitForApprovalAsync(CancellationToken token)
    {
        if (Interlocked.Exchange(ref approvalStarted, 1) != 0) throw new InvalidOperationException("AI 连接已在等待确认。");
        try
        {
            var response = new byte[1];
            await pipe.ReadExactlyAsync(response, token).ConfigureAwait(false);
            VerifyPeer(pipe, peer, peerId);
            if (response[0] != 1) throw new InvalidDataException("AI 连接未获确认。");
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(closed, this);
                monitor = MonitorAsync();
                approved = true;
            }
        }
        catch { await DisposeAsync().ConfigureAwait(false); throw; }
    }

    // Caller owns the copy and must clear it immediately after the protected RPC.
    internal byte[] CopyProof()
    {
        lock (gate)
        {
            if (closed || !approved) throw new InvalidOperationException("AI 连接尚未获确认或已结束。");
            VerifyPeer(pipe, peer, peerId);
            return (byte[])secret.Clone();
        }
    }

    internal bool MatchesServer(NamedPipeClientStream candidate)
    {
        lock (gate)
        {
            if (closed || !approved) return false;
            try { VerifyPeer(candidate, peer, peerId); return true; }
            catch (Exception error) when (error is not OutOfMemoryException) { return false; }
        }
    }

    // Proof is sent only to the same currently alive pipe server as the control
    // connection. This pins an instance; it does not authenticate the image.
    internal async Task WriteProofAsync(NamedPipeClientStream candidate, CancellationToken token)
    {
        if (!MatchesServer(candidate)) throw new IOException("扫描组件已变化，请重新连接。");
        var record = new byte[48];
        byte[]? proof = null;
        try
        {
            proof = CopyProof();
            SessionId.TryWriteBytes(record.AsSpan(0, 16));
            proof.CopyTo(record, 16);
            await candidate.WriteAsync(record, token).ConfigureAwait(false);
            await candidate.FlushAsync(token).ConfigureAwait(false);
            if (!MatchesServer(candidate)) throw new IOException("扫描组件已变化，请重新连接。");
        }
        finally { if (proof is not null) CryptographicOperations.ZeroMemory(proof); CryptographicOperations.ZeroMemory(record); }
    }

    private async Task MonitorAsync()
    {
        try
        {
            var buffer = new byte[1];
            var read = pipe.ReadAsync(buffer, monitoring.Token).AsTask();
            var exit = peer.WaitForExitAsync(monitoring.Token);
            var end = await Task.WhenAny(read, exit).ConfigureAwait(false);
            await end.ConfigureAwait(false); // EOF, unexpected bytes and peer exit all close this session.
        }
        catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException) { }
        finally
        {
            lock (gate) { closed = true; approved = false; CryptographicOperations.ZeroMemory(secret); }
            try { monitoring.Cancel(); }
            finally { pipe.Dispose(); ended.TrySetResult(); }
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (gate)
        {
            if (disposal is not null) return new ValueTask(disposal);
            closed = true; approved = false; CryptographicOperations.ZeroMemory(secret);
            return new ValueTask(disposal = DisposeCoreAsync(monitor));
        }
    }

    private async Task DisposeCoreAsync(Task? observed)
    {
        try
        {
            try { monitoring.Cancel(); }
            finally { await pipe.DisposeAsync().ConfigureAwait(false); }
            if (observed is not null) await observed.ConfigureAwait(false);
        }
        finally { peer.Dispose(); monitoring.Dispose(); ended.TrySetResult(); }
    }

    private static void VerifyPeer(NamedPipeClientStream pipe, Process peer, uint expected)
    {
        var handle = peer.SafeHandle;
        if (handle.IsInvalid || handle.IsClosed || WaitForSingleObject(handle, 0) != 258 ||
            !GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var actual) || actual != expected)
            throw new IOException("扫描组件已变化，请重新连接。");
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint processId);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(SafeProcessHandle process, uint milliseconds);
}
