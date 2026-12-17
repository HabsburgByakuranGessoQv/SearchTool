using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Search.Application;
using Search.Contracts;

namespace Search.Infrastructure.Persistence;

// SQLite owns this unnamed temporary database and removes it on close. No live
// data-directory path, database, WAL, SHM or journal is opened or cleaned here.
// The instance is not returned until framing, semantics and relationships pass.
public sealed partial class PortableWorkspaceStaging : IDisposable
{
    private readonly SqliteConnection connection;
    private readonly SemaphoreSlim gate = new(1, 1);
    private bool disposed;
    public PortableWorkspaceReceipt Receipt { get; private set; } = null!;

    private PortableWorkspaceStaging()
    {
        connection = new(new SqliteConnectionStringBuilder
        { DataSource = "", Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false, Cache = SqliteCacheMode.Private }.ConnectionString);
        try
        {
            connection.Open();
            connection.CreateFunction<string?, string?, bool>("portable_path_contains",
                (path, filter) => filter is null || path?.Contains(filter, StringComparison.OrdinalIgnoreCase) == true, isDeterministic: true);
            Execute("""
                PRAGMA page_size=4096;
                PRAGMA trusted_schema=OFF;
                PRAGMA foreign_keys=ON;
                PRAGMA temp_store=FILE;
                PRAGMA cache_size=-4096;
                PRAGMA max_page_count=524288;
                CREATE TABLE Session(
                    JobId TEXT PRIMARY KEY,Ordinal INTEGER NOT NULL UNIQUE,Started TEXT NOT NULL,
                    SelectionKind INTEGER NOT NULL,IncludedCount INTEGER NOT NULL,IncludeHistory INTEGER NOT NULL,
                    Payload BLOB NOT NULL) STRICT;
                CREATE TABLE Record(
                    JobId TEXT NOT NULL REFERENCES Session(JobId),Seq INTEGER NOT NULL,ItemId TEXT NOT NULL,
                    Role INTEGER NOT NULL,Path TEXT NOT NULL,DisplayPath TEXT NOT NULL,RecheckFrom INTEGER,IsDeferred INTEGER NOT NULL,
                    Payload BLOB NOT NULL,PRIMARY KEY(JobId,Seq)) STRICT;
                CREATE UNIQUE INDEX included_identity ON Record(JobId,ItemId) WHERE Role=0;
                CREATE INDEX item_versions ON Record(JobId,ItemId,Seq);
                CREATE INDEX recheck_source ON Record(JobId,ItemId,RecheckFrom) WHERE RecheckFrom IS NOT NULL;
                """);
            Execute(OrderedSchema);
        }
        catch (Exception error)
        {
            try { connection.Dispose(); }
            catch (Exception cleanup) { error.Data["PortableWorkspace.StageCleanup"] = cleanup; }
            throw;
        }
    }

    public static async Task<PortableWorkspaceStaging> ReadAsync(Stream source, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source); cancellationToken.ThrowIfCancellationRequested();
        var stage = new PortableWorkspaceStaging();
        try
        {
            using var interruption = cancellationToken.Register(() => SQLitePCL.raw.sqlite3_interrupt(stage.connection.Handle!));
            using (var transaction = stage.connection.BeginTransaction())
            {
                PortableSessionValidation? validation = null;
                var sessions = 0;
                var format = 0;
                var sort = "sequence";
                var receipt = await PortableWorkspaceArchive.ReadPayloadToStagingAsync(source, (record, payload, token) =>
                {
                    token.ThrowIfCancellationRequested();
                    if (record.Header is { } header) format = header.Format;
                    else if (record.Session is { } session)
                    {
                        validation = new(session, format);
                        sort = PortableViewOrder.Normalize(session.Query.Sort);
                        stage.Execute("""
                            INSERT INTO Session VALUES($job,$ordinal,$started,$kind,$count,$history,$payload)
                            """, transaction, ("$job", session.Job.Id), ("$ordinal", sessions++),
                            ("$started", session.Job.Started.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)),
                            ("$kind", (int)session.SelectionKind), ("$count", session.IncludedCount),
                            ("$history", session.IncludeHistory ? 1 : 0), ("$payload", payload.ToArray()));
                    }
                    else if (record.Result is { } result)
                    {
                        (validation ?? throw Invalid("结果缺少所属会话。")).Validate(result);
                        var item = result.Item;
                        stage.Execute("""
                            INSERT INTO Record VALUES($job,$seq,$item,$role,$path,$display,$base,$deferred,$payload)
                            """, transaction, ("$job", item.JobId), ("$seq", item.Sequence), ("$item", item.Id),
                            ("$role", (int)result.Role), ("$path", item.Path), ("$display", item.DisplayPath), ("$base", item.Recheck?.FromSequence),
                            ("$deferred", item.DeferredSearch is null ? 0 : 1), ("$payload", payload.ToArray()));
                        stage.InsertViewOrder(item, sort, transaction);
                    }
                    return ValueTask.CompletedTask;
                }, cancellationToken).ConfigureAwait(false);
                stage.ValidateRelationships(transaction, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                transaction.Commit();
                stage.Receipt = receipt;
            }
            stage.Execute("PRAGMA query_only=ON;");
            cancellationToken.ThrowIfCancellationRequested();
            return stage;
        }
        catch (Exception error)
        {
            try { stage.Dispose(); }
            catch (Exception cleanup) { error.Data["PortableWorkspace.StageCleanup"] = cleanup; }
            if (error is SqliteException { SqliteErrorCode: 9 } && cancellationToken.IsCancellationRequested)
                throw new OperationCanceledException("会话暂存已取消。", error, cancellationToken);
            if (error is SqliteException { SqliteErrorCode: 19 })
                throw new InvalidDataException("会话记录重复或引用无效，未发布任何会话。", error);
            throw;
        }
    }

    public PortableSessionSummary[] Summaries(CancellationToken cancellationToken = default) =>
        DescribeSessions(false, cancellationToken).Sessions;

    internal (PortableSessionSummary[] Sessions, Dictionary<string, string>? Captions) DescribeSessions(
        bool includeSearchCaptions, CancellationToken cancellationToken)
    {
        gate.Wait(cancellationToken);
        try
        {
            Ready();
            using var command = Command("SELECT JobId,Started,SelectionKind,IncludedCount,IncludeHistory,Payload FROM Session ORDER BY Ordinal");
            using var reader = command.ExecuteReader();
            var rows = new List<PortableSessionSummary>();
            var captions = includeSearchCaptions ? new Dictionary<string, string>(StringComparer.Ordinal) : null;
            while (ReadNext(reader, cancellationToken))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var jobId = reader.GetString(0);
                var session = Decode((byte[])reader.GetValue(5)).Session ?? throw Invalid("会话内容缺失。");
                rows.Add(new(jobId, DateTimeOffset.ParseExact(reader.GetString(1), "O", CultureInfo.InvariantCulture),
                    (ResultScopeKind)reader.GetInt32(2), reader.GetInt64(3), reader.GetInt64(4) == 1)
                    { AnnotationBoundary = session.AnnotationBoundary });
                captions?.Add(jobId, PortableSearchCaption.Describe(session.Job.Request));
            }
            cancellationToken.ThrowIfCancellationRequested();
            return (rows.ToArray(), captions);
        }
        finally { gate.Release(); }
    }

    public PortableWorkspaceSession ReadSession(string jobId, CancellationToken cancellationToken = default)
    {
        gate.Wait(cancellationToken);
        try
        {
            Ready(); cancellationToken.ThrowIfCancellationRequested();
            using var command = Command("SELECT Payload FROM Session WHERE JobId=$job", null, ("$job", jobId));
            var result = Decode(command.ExecuteScalar() as byte[] ?? throw new KeyNotFoundException("会话不存在。")).Session
                ?? throw Invalid("会话暂存内容不完整。");
            cancellationToken.ThrowIfCancellationRequested();
            return result;
        }
        finally { gate.Release(); }
    }

    // One iterator at a time; disposing it releases the connection lease.
    public IEnumerable<PortableWorkspaceResult> ReadRecords(string jobId, bool includeHistory = true,
        CancellationToken cancellationToken = default)
    {
        gate.Wait(cancellationToken);
        try
        {
            Ready();
            using var interruption = cancellationToken.Register(() => SQLitePCL.raw.sqlite3_interrupt(connection.Handle!));
            using var command = Command("SELECT Payload FROM Record WHERE JobId=$job" +
                (includeHistory ? "" : " AND Role=0") + " ORDER BY Seq", null, ("$job", jobId));
            using var reader = command.ExecuteReader();
            while (ReadNext(reader, cancellationToken))
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return Decode((byte[])reader.GetValue(0)).Result ?? throw Invalid("会话结果暂存内容不完整。");
            }
            cancellationToken.ThrowIfCancellationRequested();
        }
        finally { gate.Release(); }
    }

    private static bool ReadNext(SqliteDataReader reader, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try { return reader.Read(); }
        catch (SqliteException error) when (error.SqliteErrorCode == 9 && token.IsCancellationRequested)
        { throw new OperationCanceledException("会话读取已取消。", error, token); }
    }

    private void ValidateRelationships(SqliteTransaction transaction, CancellationToken token)
    {
        // These indexes are disk-backed. A million-result file does not require
        // a million-entry managed identity dictionary or list.
        Reject("""
            SELECT 1 FROM Record r LEFT JOIN Record b ON b.JobId=r.JobId AND b.ItemId=r.ItemId AND b.Seq=r.RecheckFrom
            WHERE r.RecheckFrom IS NOT NULL AND (b.Seq IS NULL OR b.Path<>r.Path OR b.IsDeferred<>1) LIMIT 1
            """, "重查记录的原读取记录缺失或不一致。");
        Reject("""
            SELECT 1 FROM Record r WHERE r.Role<>0 AND NOT EXISTS(
                SELECT 1 FROM Record s WHERE s.JobId=r.JobId AND s.ItemId=r.ItemId AND s.Role=0) LIMIT 1
            """, "历史或依赖记录不属于所保存的结果。");
        Reject("""
            SELECT 1 FROM Record s WHERE s.Role=0 AND EXISTS(
                SELECT 1 FROM Record r WHERE r.JobId=s.JobId AND r.ItemId=s.ItemId AND r.Seq>s.Seq) LIMIT 1
            """, "快照结果不是冻结范围内保存的最后版本。");
        Reject("""
            SELECT 1 FROM Record b WHERE b.Role=2 AND NOT EXISTS(
                SELECT 1 FROM Record r WHERE r.JobId=b.JobId AND r.ItemId=b.ItemId AND r.RecheckFrom=b.Seq) LIMIT 1
            """, "文件包含未使用的依赖记录。");
        Reject("""
            SELECT 1 FROM Session s WHERE s.IncludedCount<>(
                SELECT count(*) FROM Record r WHERE r.JobId=s.JobId AND r.Role=0) LIMIT 1
            """, "保存结果数量无法确认。");

        void Reject(string sql, string reason)
        {
            token.ThrowIfCancellationRequested();
            using var command = Command(sql, transaction);
            if (command.ExecuteScalar() is not null) throw Invalid(reason);
        }
    }

    private static PortableWorkspaceRecord Decode(byte[] bytes) =>
        JsonSerializer.Deserialize<PortableWorkspaceRecord>(bytes, Protocol.Json) ?? throw Invalid("暂存内容无法读取。");
    private void Ready() => ObjectDisposedException.ThrowIf(disposed, this);
    private SqliteCommand Command(string sql, SqliteTransaction? transaction = null, params (string Name, object? Value)[] parameters)
    {
        var command = connection.CreateCommand(); command.CommandText = sql; command.Transaction = transaction;
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }
    private void Execute(string sql, SqliteTransaction? transaction = null, params (string Name, object? Value)[] parameters)
    { using var command = Command(sql, transaction, parameters); command.ExecuteNonQuery(); }
    private static InvalidDataException Invalid(string message) => new("会话暂存未通过验证：" + message);
    public void Dispose()
    {
        gate.Wait();
        try { if (!disposed) { disposed = true; connection.Dispose(); } }
        finally { gate.Release(); }
    }
}

