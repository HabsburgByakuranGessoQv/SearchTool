using Search.Application;
using Search.Contracts;
using Search.Infrastructure.Files;

namespace Search.CoreHost;

// Internal prototype. Results must come from the trusted store at the supplied
// item sequence. The eventual response still requires a guarded output lease.
internal static class McpResultDetailsReader
{
    internal sealed record Rule(string Id, MatchStatus Match, long Count, bool CountComplete);
    internal sealed record Position(long Offset, int Length);
    internal sealed record Details(string ItemId, long Sequence, MatchStatus Match, ReadCoverage Coverage,
        long MatchCount, bool CountComplete, Rule[] Rules, int SavedRuleTotal, Position[] Positions, int SavedPositionTotal);

    internal static Details Read(McpSessionCredentials sessions, McpRevisionRequest authorization,
        string jobId, string itemId, long sequence, int ruleOffset, int positionOffset, int pageSize,
        Func<string, string, long, CancellationToken, ResultItem?> read, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(sessions); ArgumentNullException.ThrowIfNull(read);
        if (authorization is null || !McpIdentity.IsValid(jobId) || !McpIdentity.IsValid(itemId) || sequence <= 0 ||
            ruleOffset < 0 || positionOffset < 0 || pageSize is < 1 or > 100) throw new ArgumentException("匹配详情请求无效。");
        var (work, approved) = sessions.BeginScopedWork(authorization.ConnectionId, jobId, authorization.Revision, authorization.ScopeId);
        McpHistoryRootsLease.ResultLease? held = null; var acquiring = false; var cleanupCertain = true;
        Exception? failure = null; Details? result = null;
        try
        {
            if (approved is not McpApprovalPathScope scope || sequence > scope.BoundaryFor(jobId)) throw new McpAccessDeniedException();
            using var stopping = CancellationTokenSource.CreateLinkedTokenSource(token, work.Token);
            stopping.Token.ThrowIfCancellationRequested();
            var item = read(jobId, itemId, sequence, stopping.Token);
            if (item is null || item.Id != itemId || item.JobId != jobId || item.Sequence != sequence) throw new McpAccessDeniedException();
            acquiring = true; held = scope.OpenResult(item); acquiring = false; held.Verify();
            if (!Enum.IsDefined(item.Match) || !Enum.IsDefined(item.Coverage) || item.MatchCount < 0 || item.RuleResults is null || item.Locations is null ||
                ruleOffset > item.RuleResults.Length || positionOffset > item.Locations.Length)
                throw new InvalidDataException("匹配详情无法确认。");
            var rules = item.RuleResults.Skip(ruleOffset).Take(pageSize).Select(rule =>
            {
                if (rule is null || rule.RuleId is null || rule.RuleId.Length != 0 && !McpIdentity.IsValid(rule.RuleId) || !Enum.IsDefined(rule.Match) || rule.MatchCount < 0)
                    throw new InvalidDataException("匹配详情无法确认。");
                var count = McpCountProjection.Project(item, rule.MatchCount, rule.CountComplete);
                return new Rule(rule.RuleId, rule.Match, count.Count, count.Complete);
            }).ToArray();
            var positions = item.Locations.Skip(positionOffset).Take(pageSize).Select(location =>
            {
                if (location is null || location.Offset < 0 || location.Length < 0 || location.Offset > long.MaxValue - location.Length)
                    throw new InvalidDataException("匹配位置无法确认。");
                return new Position(location.Offset, location.Length);
            }).ToArray();
            stopping.Token.ThrowIfCancellationRequested(); held.Verify(); scope.Verify();
            var overall = McpCountProjection.ProjectOverall(item);
            result = new(itemId, sequence, item.Match, item.Coverage, overall.Count, overall.Complete,
                rules, item.RuleResults.Length, positions, item.Locations.Length);
        }
        catch (Exception error)
        {
            if (acquiring && !McpHistorySourceCoordinator.AcquisitionCleanupConfirmed(error)) cleanupCertain = false;
            failure = error;
        }
        finally
        {
            try { if (held is not null) McpAcquisitionCleanup.DisposeAll([held], failure); }
            catch { cleanupCertain = false; throw; }
            finally { if (cleanupCertain) work.ConfirmFinished(); }
        }
        if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        return result ?? throw new InvalidDataException("匹配详情无法确认。");
    }
}
