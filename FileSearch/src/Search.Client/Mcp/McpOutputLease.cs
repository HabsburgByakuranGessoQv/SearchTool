using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using Search.Contracts;

namespace Search.Client;

// The adapter and Host use this protocol, but production grant creation remains disabled.
// PID checks retain a process handle; they are not executable authentication.
internal sealed class McpOutputLease(NamedPipeClientStream pipe, Process peer, uint peerId, string id) : IAsyncDisposable
{
    private int completionStarted;

    internal static async Task<McpOutputLease> OpenPipeAsync(string name, McpRevisionRequest request, CancellationToken token)
        => await OpenCoreAsync(name, request, null, token, null).ConfigureAwait(false);

    [SupportedOSPlatform("windows")]
    internal static async Task<McpOutputLease> OpenSecurePipeAsync(string name, McpRevisionRequest request,
        McpControlSession session, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(session);
        return await OpenCoreAsync(name, request, session, token, null).ConfigureAwait(false);
    }

    [SupportedOSPlatform("windows")]
    internal static Task<McpOutputLease> OpenSecurePipeForChecksAsync(string name, McpRevisionRequest request,
        McpControlSession session, CancellationToken token, Func<Task> afterAdmission) =>
        OpenCoreAsync(name, request, session, token, afterAdmission);

    private static async Task<McpOutputLease> OpenCoreAsync(string name, McpRevisionRequest request,
        McpControlSession? session, CancellationToken token, Func<Task>? afterAdmission)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!McpIdentity.IsValid(request.ConnectionId) || request.Revision < 0 || request.ScopeId == Guid.Empty)
            throw new ArgumentException("Invalid authorization revision.", nameof(request));
        var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        Process? peer = null;
        try
        {
            await pipe.ConnectAsync(3000, token).ConfigureAwait(false);
            if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var pid) || pid == 0)
                throw new IOException("Lease peer PID unavailable.");
            peer = Process.GetProcessById(checked((int)pid));
            VerifyPeer(pipe, peer, pid);
            var id = Guid.NewGuid().ToString("N");
            if (session is not null && (!OperatingSystem.IsWindows() || !session.MatchesServer(pipe)))
                throw new IOException("Lease peer identity unconfirmed.");
            var command = session is null ? "mcpBeginDelivery" : "mcpSecureBeginDelivery";
            await Frames.WriteAsync(pipe, new RpcRequest(command, id, JsonSerializer.SerializeToElement(request, Protocol.Json)), token).ConfigureAwait(false);
            if (session is not null)
            {
                if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
                await session.WriteProofAsync(pipe, token).ConfigureAwait(false);
            }
            Validate(await Frames.ReadAsync<RpcResponse>(pipe, token).ConfigureAwait(false), id);
            if (afterAdmission is not null) await afterAdmission().ConfigureAwait(false);
            if (session is not null && (!OperatingSystem.IsWindows() || !session.MatchesServer(pipe)))
            {
                // No output was handed to the adapter. A confirmed cancel may
                // release this admission; a failed exchange remains unresolved.
                using var cancelDeadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                cancelDeadline.CancelAfter(TimeSpan.FromSeconds(2));
                try
                {
                    VerifyPeer(pipe, peer, pid);
                    await Frames.WriteAsync(pipe, new RpcRequest("mcpCancelDelivery", id, JsonSerializer.SerializeToElement(new { })), cancelDeadline.Token).ConfigureAwait(false);
                    Validate(await Frames.ReadAsync<RpcResponse>(pipe, cancelDeadline.Token).ConfigureAwait(false), id);
                }
                catch (Exception error) when (error is not OutOfMemoryException) { }
                throw new IOException("Lease peer identity unconfirmed.");
            }
            return new(pipe, peer, pid, id);
        }
        catch { peer?.Dispose(); await pipe.DisposeAsync().ConfigureAwait(false); throw; }
    }

    internal Task ConfirmAsync(CancellationToken token) => CompleteAsync("mcpFinishDelivery", token);

    // Only valid before the adapter returns a sensitive result to the SDK.
    internal Task CancelBeforeOutputAsync(CancellationToken token) => CompleteAsync("mcpCancelDelivery", token);

    private async Task CompleteAsync(string command, CancellationToken token)
    {
        if (Interlocked.Exchange(ref completionStarted, 1) != 0)
            throw new InvalidOperationException("Lease completion has already been attempted.");
        VerifyPeer(pipe, peer, peerId);
        await Frames.WriteAsync(pipe, new RpcRequest(command, id, JsonSerializer.SerializeToElement(new { })), token).ConfigureAwait(false);
        Validate(await Frames.ReadAsync<RpcResponse>(pipe, token).ConfigureAwait(false), id);
        // The complete matching receipt arrived on the original, already verified
        // connected pipe. Normal peer exit immediately after writing that receipt
        // does not invalidate it. No reconnect, EOF acceptance or retry is allowed.
    }

    private static void VerifyPeer(NamedPipeClientStream pipe, Process peer, uint expected)
    {
        var handle = peer.SafeHandle;
        if (handle.IsInvalid || handle.IsClosed || WaitForSingleObject(handle, 0) != 258 ||
            !GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var confirmed) || confirmed != expected)
            throw new IOException("Lease peer identity unconfirmed.");
    }

    private static void Validate(RpcResponse reply, string id)
    {
        if (!reply.Ok || reply.RequestId != id || reply.Payload.ValueKind != JsonValueKind.True ||
            reply.Error is not null || reply.ErrorCode is not null || reply.WaitingForReadBudget || reply.ReadingProgress)
            throw new InvalidDataException("Lease outcome is unconfirmed.");
    }

    public async ValueTask DisposeAsync()
    {
        try { await pipe.DisposeAsync().ConfigureAwait(false); }
        finally { peer.Dispose(); }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint processId);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(SafeProcessHandle process, uint milliseconds);
}
