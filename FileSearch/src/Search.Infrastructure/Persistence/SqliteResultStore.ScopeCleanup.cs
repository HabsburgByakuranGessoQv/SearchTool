using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Search.Infrastructure.Persistence;

public sealed partial class SqliteResultStore
{
    private readonly object scopeDisposeGate = new();
    private readonly CancellationTokenSource scopeCleanupStopping = new();
    private Task scopeCleanupTask = Task.CompletedTask;
    private bool scopeCleanupRunning, scopeCleanupClosing;
    private Exception? scopeCleanupFailure;

    /// <summary>The current bounded-batch cleanup, including its original failure if any.</summary>
    public Task ResultScopeCleanup { get { lock (gate) return scopeCleanupTask; } }

    private void ScopeCleanupHealthy()
    {
        if (scopeCleanupFailure is { } error)
            throw new IOException("未采用的结果范围清理失败，暂时无法创建新范围。原任务仍可使用。", error);
    }

    private const string PendingScopeCleanupSql = """
        SELECT Id FROM ResultScope WHERE Abandoned=1
        AND NOT EXISTS(SELECT 1 FROM Job WHERE ResultScopeId=ResultScope.Id) LIMIT 1
        """;

    private bool MarkUnusedResultScopes()
    {
        using var tx = connection.BeginTransaction(deferred: false);
        var pending = Execute("UPDATE ResultScope SET Abandoned=1 WHERE NOT EXISTS(SELECT 1 FROM Job WHERE ResultScopeId=ResultScope.Id)", tx);
        tx.Commit();
        return pending != 0;
    }

    private bool AbandonResultScope(string commandId, SqliteTransaction tx) => Execute("""
        UPDATE ResultScope SET Abandoned=1 WHERE Id=$id
        AND NOT EXISTS(SELECT 1 FROM Job WHERE ResultScopeId=ResultScope.Id)
        """, tx, ("$id", commandId)) != 0;

    private void ScheduleScopeCleanup()
    {
        lock (gate)
        {
            if (scopeCleanupRunning || scopeCleanupClosing || scopeCleanupFailure is not null) return;
            scopeCleanupRunning = true;
            // Cleanup must not inherit a source-RPC's observer or execution context.
            if (ExecutionContext.IsFlowSuppressed()) scopeCleanupTask = Task.Run(CleanupResultScopesAsync);
            else { using (ExecutionContext.SuppressFlow()) scopeCleanupTask = Task.Run(CleanupResultScopesAsync); }
            _ = scopeCleanupTask.ContinueWith(task => { _ = task.Exception; }, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    private async Task CleanupResultScopesAsync()
    {
        try
        {
            while (true)
            {
                lock (gate)
                {
                    if (scopeCleanupClosing || scopeCleanupStopping.IsCancellationRequested)
                    { scopeCleanupRunning = false; return; }
                    ReadyWrite();
                    // Avoid obtaining a write reservation when another store or the
                    // previous batch has already reclaimed the last abandoned scope.
                    using (var pending = Command(PendingScopeCleanupSql))
                        if (pending.ExecuteScalar() is not string)
                        { scopeCleanupRunning = false; return; }
                    using var tx = connection.BeginTransaction(deferred: false);
                    // The read-only probe is only a hint; recheck under the writer transaction.
                    using var next = Command(PendingScopeCleanupSql, tx);
                    if (next.ExecuteScalar() is not string id)
                    { tx.Commit(); scopeCleanupRunning = false; return; }
                    Execute("""
                        DELETE FROM ResultScopeMember WHERE ScopeId=$id AND Ordinal IN(
                            SELECT Ordinal FROM ResultScopeMember WHERE ScopeId=$id ORDER BY Ordinal LIMIT 256)
                        """, tx, ("$id", id));
                    if (Convert.ToInt64(Scalar("SELECT EXISTS(SELECT 1 FROM ResultScopeMember WHERE ScopeId=$id)", tx, ("$id", id)), CultureInfo.InvariantCulture) == 0)
                        Execute("DELETE FROM ResultScope WHERE Id=$id AND NOT EXISTS(SELECT 1 FROM Job WHERE ResultScopeId=$id)", tx, ("$id", id));
                    tx.Commit();
                }
                // Release the writer between small batches so Stop/Cancel can take their turn.
                await Task.Delay(1, scopeCleanupStopping.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (scopeCleanupStopping.IsCancellationRequested)
        { lock (gate) scopeCleanupRunning = false; }
        catch (Exception error)
        {
            lock (gate) { scopeCleanupFailure ??= error; scopeCleanupRunning = false; }
            throw;
        }
    }
}
