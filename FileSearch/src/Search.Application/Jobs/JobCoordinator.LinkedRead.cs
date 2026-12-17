namespace Search.Application;

public sealed partial class JobCoordinator
{
    // A future authorized discovery producer supplies and owns this completed session.
    // This path never asks ordinary discovery/reader APIs to follow the alias.
    private Task<Search.Contracts.ResultItem?> ReadLinkedAsync(Run run, ContentReadSession session)
    {
        if (session is not ILinkedContentReadSession { LinkedMetadata: { } metadata } linked ||
            session.Coverage != Search.Contracts.ReadCoverage.Complete || session.SourceChangedDuringRead || session.Protected)
            throw new InvalidDataException("链接扫描需要完成来源核对的独立文字会话。");
        var resource = LinkedResourceFilter.Select(run.Info.Request, linked.LinkedSource, metadata, run.Cancellation.Token);
        return resource is null ? Task.FromResult<Search.Contracts.ResultItem?>(null) : EvaluateAsync();

        async Task<Search.Contracts.ResultItem?> EvaluateAsync() =>
            await ReadAsync(run, resource!, linkedSession: session).ConfigureAwait(false);
    }
}
