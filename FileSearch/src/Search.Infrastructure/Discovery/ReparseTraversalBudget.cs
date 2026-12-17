namespace Search.Infrastructure.Discovery;

internal enum ReparseTraversalAdmission { Accepted, AlreadyVisited, Exhausted }

/// <summary>One task-wide physical-directory budget. Admission is not target authorization.</summary>
internal sealed class ReparseTraversalBudget
{
    private readonly object gate = new();
    private readonly HashSet<ReparseFileIdentity> visited = [];
    private readonly int maximumAttempts, maximumDirectories, maximumDepth;
    private int attempts;

    internal ReparseTraversalBudget(int maximumAttempts = 32768, int maximumDirectories = 8192, int maximumDepth = 128)
    {
        if (maximumAttempts is < 1 or > 32768 || maximumDirectories is < 1 or > 8192 ||
            maximumDirectories > maximumAttempts || maximumDepth is < 1 or > 128) throw new ArgumentOutOfRangeException();
        this.maximumAttempts = maximumAttempts;
        this.maximumDirectories = maximumDirectories;
        this.maximumDepth = maximumDepth;
    }

    // Register every authorized ordinary directory too, before enumeration. Retain entries
    // after branch completion to prevent aliases from restarting a completed traversal.
    internal ReparseTraversalAdmission Admit(ReparseFileIdentity identity, int depth, CancellationToken token)
    {
        if (!identity.Valid || depth < 0) throw new ArgumentException("目录身份或层级无效。");
        lock (gate)
        {
            token.ThrowIfCancellationRequested();
            if (attempts >= maximumAttempts) return ReparseTraversalAdmission.Exhausted;
            attempts++;
            if (depth > maximumDepth) return ReparseTraversalAdmission.Exhausted;
            if (visited.Contains(identity)) return ReparseTraversalAdmission.AlreadyVisited;
            if (visited.Count >= maximumDirectories) return ReparseTraversalAdmission.Exhausted;
            visited.Add(identity);
            return ReparseTraversalAdmission.Accepted;
        }
    }
}
