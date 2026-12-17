using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text.Json;
using Search.Contracts;

namespace Search.Client;

// Internal transport, not yet connected to a desktop UI or production Host.
// The verifier must pin the desktop-owned Host, not merely any same-user pipe.
internal sealed class McpDesktopAdminClient : IDisposable
{
    private readonly object gate = new();
    private readonly string pipeName;
    private readonly Func<NamedPipeClientStream, bool> verify;
    private readonly byte[] seed;
    private readonly CancellationTokenSource lifetime = new();
    private bool closed;

    internal McpDesktopAdminClient(string pipeName, ReadOnlySpan<byte> seed, Func<NamedPipeClientStream, bool> verify)
    {
        if (seed.Length != 32) throw new ArgumentException("Invalid desktop seed.", nameof(seed));
        this.pipeName = pipeName; this.verify = verify ?? throw new ArgumentNullException(nameof(verify));
        this.seed = seed.ToArray();
    }

    internal async Task<McpPendingSession[]> PendingAsync(CancellationToken token)
    {
        var result = await CallAsync<McpPendingSession[]>("mcpDesktopPending", new { }, token).ConfigureAwait(false);
        if (result.Length > 32 || result.Any(item => item is null || item.SessionId == Guid.Empty || !McpIdentity.IsValid(item.Label)) ||
            result.Select(item => item.SessionId).Distinct().Count() != result.Length)
            throw new InvalidDataException("待审批连接无法确认。");
        return result;
    }

    internal async Task<McpConnectionInfo[]> ConnectionsAsync(CancellationToken token)
    {
        var result = await CallAsync<McpConnectionInfo[]>("mcpDesktopConnections", new { }, token).ConfigureAwait(false);
        if (result.Length > 32 || result.Any(item => item is null || item.SessionId == Guid.Empty || !McpIdentity.IsValid(item.Label) ||
            item.State is not ("pending" or "active" or "ending")) || result.Select(item => item.SessionId).Distinct().Count() != result.Length)
            throw new InvalidDataException("连接状态无法确认。");
        return result;
    }

    internal async Task<bool> IsEnabledAsync(CancellationToken token) =>
        (await CallAsync<McpDesktopEnabled>("mcpDesktopState", new { }, token).ConfigureAwait(false)).Enabled;

    internal async Task SetEnabledAsync(bool enabled, CancellationToken token)
    {
        if (!await CallAsync<bool>("mcpDesktopSetEnabled", new McpDesktopEnabled(enabled), token).ConfigureAwait(false))
            throw new InvalidDataException("AI 接入状态无法确认。");
    }

    internal async Task ApproveAsync(Guid id, string[] jobs, string[] roots, CancellationToken token, bool allowContent = false)
    {
        ArgumentNullException.ThrowIfNull(jobs); ArgumentNullException.ThrowIfNull(roots);
        var jobSnapshot = (string[])jobs.Clone(); var rootSnapshot = (string[])roots.Clone();
        if (id == Guid.Empty || jobSnapshot.Length is < 1 or > 1000 || rootSnapshot.Length is < 1 or > 32 ||
            jobSnapshot.Any(job => !McpIdentity.IsValid(job)) || jobSnapshot.Distinct(StringComparer.Ordinal).Count() != jobSnapshot.Length ||
            rootSnapshot.Any(string.IsNullOrWhiteSpace))
            throw new ArgumentException("审批信息无效。");
        foreach (var root in rootSnapshot) ScanPathTextContract.Validate(root);
        if (!await CallAsync<bool>("mcpDesktopApprove", new McpDesktopApproval(id, jobSnapshot, rootSnapshot, allowContent), token).ConfigureAwait(false))
            throw new InvalidDataException("审批结果无法确认。");
    }

    internal async Task RetireAsync(Guid id, CancellationToken token)
    {
        if (id == Guid.Empty) throw new ArgumentException("审批信息无效。");
        if (!await CallAsync<bool>("mcpDesktopRetire", new McpDesktopRetirement(id), token).ConfigureAwait(false))
            throw new InvalidDataException("撤销结果无法确认。");
    }

    private async Task<T> CallAsync<T>(string command, object payload, CancellationToken token)
    {
        byte[] proof;
        CancellationToken owner;
        lock (gate) { ObjectDisposedException.ThrowIf(closed, this); proof = (byte[])seed.Clone(); owner = lifetime.Token; }
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token, owner);
            deadline.CancelAfter(TimeSpan.FromSeconds(65));
            await using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await pipe.ConnectAsync(3000, deadline.Token).ConfigureAwait(false);
            if (!verify(pipe)) throw new IOException("扫描组件已变化，审批结果无法确认。");
            var id = Guid.NewGuid().ToString("N");
            await Frames.WriteAsync(pipe, new RpcRequest(command, id, JsonSerializer.SerializeToElement(payload, Protocol.Json)), deadline.Token).ConfigureAwait(false);
            await pipe.WriteAsync(proof, deadline.Token).ConfigureAwait(false); await pipe.FlushAsync(deadline.Token).ConfigureAwait(false);
            var response = await Frames.ReadAsync<RpcResponse>(pipe, deadline.Token).ConfigureAwait(false);
            if (!verify(pipe) || response.RequestId != id || response.WaitingForReadBudget || response.ReadingProgress)
                throw new InvalidDataException("审批结果无法确认。");
            if (!response.Ok) throw new SearchServiceException(response.Error ?? "审批未完成。", response.ErrorCode);
            if (response.Error is not null || response.ErrorCode is not null) throw new InvalidDataException("审批结果无法确认。");
            return response.Payload.Deserialize<T>(Protocol.Json) ?? throw new InvalidDataException("审批结果无法确认。");
        }
        finally { CryptographicOperations.ZeroMemory(proof); }
    }

    public void Dispose()
    {
        lock (gate) { if (closed) return; closed = true; CryptographicOperations.ZeroMemory(seed); }
        lifetime.Cancel();
    }
}
