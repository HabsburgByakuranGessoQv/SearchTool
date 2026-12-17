using System.Security.Cryptography;
using Search.Application;
using Search.Contracts;

namespace Search.CoreHost;

// Dormant desktop authority. A caller must deliver the seed only over the
// original desktop/child Host's inherited private channel, verify the Host on
// each desktop connection, and close this authority when the desktop is lost.
internal sealed class McpDesktopAuthority : IDisposable
{
    private readonly object gate = new();
    private readonly byte[] digest;
    private readonly McpSessionCredentials sessions;
    private bool closed;
    private Task? drain;

    internal McpDesktopAuthority(ReadOnlySpan<byte> seed, McpSessionCredentials sessions)
    {
        if (seed.Length != 32) throw new ArgumentException("Invalid desktop authority seed.", nameof(seed));
        this.sessions = sessions ?? throw new ArgumentNullException(nameof(sessions));
        digest = SHA256.HashData(seed);
    }

    internal McpPendingSession[] Pending(ReadOnlySpan<byte> proof)
    {
        lock (gate) { Require(proof); return sessions.Pending(); }
    }
    internal McpConnectionInfo[] Connections(ReadOnlySpan<byte> proof)
    { lock (gate) { Require(proof); return sessions.Connections(); } }

    internal void Approve(ReadOnlySpan<byte> proof, Guid sessionId, string[] jobs, IMcpAuthorizationScope? scope = null, bool allowContent = false)
    {
        lock (gate) { Require(proof); sessions.Approve(sessionId, jobs, scope, allowContent); }
    }

    // Used for both denying a pending request and revoking an active session.
    // A confirmed result still waits for admitted output to drain.
    internal Task RetireAndDrainAsync(ReadOnlySpan<byte> proof, Guid sessionId)
    {
        lock (gate) { Require(proof); return sessions.RetireAndDrainAsync(sessionId); }
    }

    internal bool Enabled(ReadOnlySpan<byte> proof) { lock (gate) { Require(proof); return sessions.AdmissionsEnabled; } }
    internal Task SetEnabledAsync(ReadOnlySpan<byte> proof, bool enabled)
    {
        lock (gate)
        {
            Require(proof);
            if (enabled) { sessions.EnableAdmissions(); return Task.CompletedTask; }
            return sessions.DisableAndDrainAsync();
        }
    }

    private void Require(ReadOnlySpan<byte> proof)
    {
        if (closed || proof.Length != 32) throw new McpAccessDeniedException();
        var supplied = SHA256.HashData(proof);
        try { if (!CryptographicOperations.FixedTimeEquals(digest, supplied)) throw new McpAccessDeniedException(); }
        finally { CryptographicOperations.ZeroMemory(supplied); }
    }

    internal Task CloseAndDrainAsync()
    {
        lock (gate)
        {
            if (drain is not null) return drain;
            closed = true; CryptographicOperations.ZeroMemory(digest);
            return drain = sessions.CloseAndDrainAsync();
        }
    }

    public void Dispose()
    {
        var pending = CloseAndDrainAsync();
        _ = pending.ContinueWith(task => _ = task.Exception, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }
}
