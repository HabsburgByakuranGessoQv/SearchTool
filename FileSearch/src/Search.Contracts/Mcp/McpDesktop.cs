namespace Search.Contracts;

// Labels identify a local connection request; they do not authenticate a client.
public sealed record McpPendingSession(Guid SessionId, string Label);
public sealed record McpConnectionInfo(Guid SessionId, string Label, string State);
public sealed record McpDesktopApproval(Guid SessionId, string[] Jobs, string[] Roots, bool AllowContent = false);
public sealed record McpDesktopRetirement(Guid SessionId);
public sealed record McpDesktopEnabled(bool Enabled);
