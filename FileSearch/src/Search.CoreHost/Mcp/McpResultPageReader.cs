using Search.Application;
using Search.Contracts;
using Search.Infrastructure.Files;

namespace Search.CoreHost;

// Internal preparation only, not routed as an RPC. The caller must protect the
// eventual response with a matching output lease and must not expose raw store DTOs.
// NextCursor is an internal store cursor and may contain a path; it must be wrapped
// in a session-bound opaque token before any external response.
internal static class McpResultPageReader
{
    internal sealed record Item(string Id, long Sequence, string Name, bool IsDirectory,
        long Size, MatchStatus Match, ReadCoverage Coverage, long MatchCount, bool CountComplete);
    internal sealed record Page(Item[] Items, long Boundary, string? NextCursor);

    internal static Page ReadProtected(McpSessionCredentials sessions, McpCursorProtector protector,
        McpRevisionRequest authorization, string jobId, string? token, int pageSize,
        Func<PageRequest, CancellationToken, ResultPage> query, CancellationToken cancellation,
        string? filter = null, string? extension = null, ResultView view = ResultView.Legacy,
        string[]? folders = null, string[]? ruleIds = null)
    {
        ArgumentNullException.ThrowIfNull(protector);
        var cursor = token is null ? null : protector.Unprotect(token, authorization, jobId);
        var page = Read(sessions, authorization, jobId, cursor, pageSize, query, cancellation, filter, extension, view, folders, ruleIds);
        cancellation.ThrowIfCancellationRequested();
        return page with { NextCursor = page.NextCursor is null ? null : protector.Protect(page.NextCursor, authorization, jobId) };
    }

    internal static Page Read(McpSessionCredentials sessions, McpRevisionRequest authorization,
        string jobId, string? cursor, int pageSize, Func<PageRequest, CancellationToken, ResultPage> query,
        CancellationToken token, string? filter = null, string? extension = null, ResultView view = ResultView.Legacy,
        string[]? folders = null, string[]? ruleIds = null)
    {
        ArgumentNullException.ThrowIfNull(sessions); ArgumentNullException.ThrowIfNull(authorization); ArgumentNullException.ThrowIfNull(query);
        if (!McpIdentity.IsValid(jobId) || pageSize is < 1 or > 100 || cursor is { Length: > 32768 } ||
            filter is { Length: > 1024 } || extension is { Length: > 64 } || !Enum.IsDefined(view) ||
            filter is not null && !PreviewLayoutContract.WellFormed(filter) || extension is not null && !PreviewLayoutContract.WellFormed(extension) ||
            folders is { Length: > 8 } || folders is not null && folders.Any(path => string.IsNullOrWhiteSpace(path) || path.Length > 4096 || !PreviewLayoutContract.WellFormed(path)) ||
            ruleIds is { Length: > 32 } || ruleIds is not null && ruleIds.Any(id => !McpIdentity.IsValid(id)))
            throw new ArgumentException("AI 结果查询无效。");
        var (work, approved) = sessions.BeginScopedWork(authorization.ConnectionId, jobId, authorization.Revision, authorization.ScopeId);
        var acquired = new List<IDisposable>(); var cleanupCertain = true; var acquiring = false;
        Exception? failure = null; Page? result = null;
        try
        {
            if (approved is not McpApprovalPathScope scope) throw new McpAccessDeniedException();
            using var stopping = CancellationTokenSource.CreateLinkedTokenSource(token, work.Token);
            var boundary = scope.BoundaryFor(jobId);
            foreach (var folder in folders ?? [])
            {
                stopping.Token.ThrowIfCancellationRequested(); acquiring = true;
                var lease = scope.OpenFilterDirectory(jobId, folder);
                try { acquired.Add(lease); acquiring = false; }
                catch (Exception error) { McpAcquisitionCleanup.DisposeAll([lease], error); throw; }
                lease.Verify();
            }
            var page = query(new PageRequest(jobId, boundary, cursor, Filter: filter, Extension: extension, PageSize: pageSize,
                Folders: folders, RuleIds: ruleIds, View: view), stopping.Token);
            stopping.Token.ThrowIfCancellationRequested();
            if (page is null || page.Boundary != boundary || page.Items is null || page.Items.Length > pageSize ||
                page.NextCursor is { Length: > 32768 }) throw new InvalidDataException("结果页无法确认。");
            var items = new List<Item>(page.Items.Length);
            foreach (var item in page.Items)
            {
                stopping.Token.ThrowIfCancellationRequested();
                acquiring = true;
                var lease = scope.OpenResult(item);
                try { acquired.Add(lease); acquiring = false; }
                catch (Exception error) { McpAcquisitionCleanup.DisposeAll([lease], error); throw; }
                lease.Verify();
                if (!McpIdentity.IsValid(item.Id) || item.JobId != jobId || item.Sequence <= 0 || item.Sequence > boundary ||
                    item.Size < 0 || item.MatchCount < 0 || !Enum.IsDefined(item.Match) || !Enum.IsDefined(item.Coverage) ||
                    string.IsNullOrEmpty(item.Name) || item.Name.Length > 1024 || Path.IsPathRooted(item.Name))
                    throw new InvalidDataException("结果项无法确认。");
                var count = McpCountProjection.ProjectOverall(item);
                items.Add(new(item.Id, item.Sequence, item.Name, item.IsDirectory, item.Size, item.Match,
                    item.Coverage, count.Count, count.Complete));
            }
            stopping.Token.ThrowIfCancellationRequested(); scope.Verify();
            foreach (var held in acquired.Cast<McpHistoryRootsLease.ResultLease>()) held.Verify();
            result = new(items.ToArray(), boundary, page.NextCursor);
        }
        catch (Exception error)
        {
            if (acquiring && !McpHistorySourceCoordinator.AcquisitionCleanupConfirmed(error)) cleanupCertain = false;
            failure = error;
        }
        finally
        {
            try { McpAcquisitionCleanup.DisposeAll(acquired.AsEnumerable().Reverse(), failure); }
            catch { cleanupCertain = false; throw; }
            finally { if (cleanupCertain) work.ConfirmFinished(); }
        }
        if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        return result ?? throw new InvalidDataException("结果页无法确认。");
    }
}
