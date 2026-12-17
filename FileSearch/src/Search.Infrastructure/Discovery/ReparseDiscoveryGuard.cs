namespace Search.Infrastructure.Discovery;

/// <summary>One instance per discovery task, retained across ordinary and linked branches.</summary>
internal sealed class ReparseDiscoveryGuard
{
    private readonly ReparseTraversalBudget budget = new();
    internal void Admit(ReparseDirectoryIdentity observed, int depth, CancellationToken token,
        ReparseFileIdentity? expectedDirectory = null, ReparseFileIdentity? expectedLink = null,
        ReparseFileIdentity? expectedTarget = null)
    {
        token.ThrowIfCancellationRequested();
        if (expectedDirectory is { } directory && directory != observed.Directory ||
            expectedLink is { } link && link != observed.Link || expectedTarget is { } target && target != observed.Target)
            throw new IOException("发现后目录或链接身份发生变化，未展开新对象。");
        if (budget.Admit(observed.Directory, depth, token) != ReparseTraversalAdmission.Accepted)
            throw new IOException("目录物理身份重复、形成循环或超出任务预算，不能报告完整发现。");
    }
}
