using Microsoft.Data.Sqlite;
using Search.Application;
using Search.Contracts;

namespace Search.Infrastructure.Persistence;

public sealed partial class SqliteResultStore : IResultAnnotationStore
{
    private const string AnnotationColumns = """
        a.JobId,a.ItemId,a.Seq,a.SourceIdentity,a.Revision,a.Mark,a.Note,a.UpdatedTicks,a.SourceHash,length(a.Note)
        """;

    public ResultAnnotationReadResponse ReadAnnotations(ResultAnnotationReadRequest request, CancellationToken cancellationToken = default)
    {
        request = ResultAnnotationContract.Copy(request);
        return QueryRecheckInput(cancellationToken, () =>
        {
            using var transaction = queryConnection.BeginTransaction(deferred: true);
            var currentBoundary = ReadAnnotationBoundary(queryConnection, transaction);
            var boundary = request.Boundary ?? currentBoundary;
            if (boundary > currentBoundary) throw new ArgumentException("标记读取范围尚不存在，请重新读取。");
            var entries = new ResultAnnotationEntry[request.Items.Length];
            for (var index = 0; index < entries.Length; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var key = request.Items[index];
                var observation = ReadAnnotationObservation(queryConnection, transaction, key);
                var annotation = observation is null ? null : ReadAnnotationSnapshot(queryConnection, transaction, key.Sequence, boundary: boundary);
                if (annotation is not null) ValidateAnnotationObservation(annotation, observation);
                entries[index] = new(key, observation is null ? null : ResultAnnotationContract.SourceIdentity(observation),
                    observation?.SourceHash?.ToUpperInvariant(), annotation);
            }
            cancellationToken.ThrowIfCancellationRequested();
            transaction.Commit();
            return new ResultAnnotationReadResponse(entries, boundary);
        });
    }

    public ResultAnnotationReceipt? GetAnnotationReceipt(Guid commandId, CancellationToken cancellationToken = default)
    {
        if (commandId == Guid.Empty) throw new ArgumentException("标记批次身份无效。", nameof(commandId));
        return QueryRecheckInput(cancellationToken, () =>
        {
            using var transaction = queryConnection.BeginTransaction(deferred: true);
            var receipt = ReadAnnotationReceipt(queryConnection, transaction, commandId);
            cancellationToken.ThrowIfCancellationRequested();
            transaction.Commit();
            return receipt;
        });
    }

    public ResultAnnotationReceipt ApplyAnnotations(ResultAnnotationMutationRequest request, CancellationToken cancellationToken = default)
    {
        request = ResultAnnotationContract.Copy(request);
        var requestHash = ResultAnnotationContract.RequestHash(request);
        return CommitAnnotations(cancellationToken, transaction =>
        {
            if (ReadAnnotationReceipt(connection, transaction, request.CommandId) is { } prior)
                return RequireSameAnnotationCommand(prior, requestHash);
            var changes = new List<AnnotationChange>(request.Items.Length);
            var now = DateTimeOffset.UtcNow;
            foreach (var mutation in request.Items)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var observation = ReadAnnotationObservation(connection, transaction, mutation.Key);
                if (observation is null || ResultAnnotationContract.SourceIdentity(observation) != mutation.SourceIdentity)
                    throw AnnotationConflict();
                var before = ReadAnnotationSnapshot(connection, transaction, mutation.Key.Sequence);
                if (before is not null) ValidateAnnotationObservation(before, observation);
                if ((before?.Revision ?? 0) != mutation.ExpectedRevision) throw AnnotationConflict();
                var after = ResultAnnotationContract.Copy(new ResultAnnotationSnapshot(mutation.Key, mutation.SourceIdentity,
                    checked(mutation.ExpectedRevision + 1), mutation.Mark, mutation.Note, now, observation.SourceHash));
                changes.Add(new(after, mutation.ExpectedRevision));
            }
            return AppendAnnotations(transaction, request.CommandId, requestHash, now, null, changes, cancellationToken);
        });
    }

    public ResultAnnotationReceipt UndoAnnotations(ResultAnnotationUndoRequest request, CancellationToken cancellationToken = default)
    {
        request = ResultAnnotationContract.Copy(request);
        var requestHash = ResultAnnotationContract.RequestHash(request);
        return CommitAnnotations(cancellationToken, transaction =>
        {
            if (ReadAnnotationReceipt(connection, transaction, request.CommandId) is { } prior)
                return RequireSameAnnotationCommand(prior, requestHash);
            var original = ReadAnnotationReceipt(connection, transaction, request.OriginalCommandId);
            if (original is null || original.UndoOf is not null) throw AnnotationConflict();
            using (var undone = AnnotationCommand(connection, transaction,
                "SELECT 1 FROM ResultAnnotationCommand WHERE UndoOf=$id", ("$id", request.OriginalCommandId.ToString("D"))))
                if (undone.ExecuteScalar() is not null) throw AnnotationConflict();
            var changes = new List<AnnotationChange>(original.Items.Length);
            var now = DateTimeOffset.UtcNow;
            foreach (var version in original.Items)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var current = ReadAnnotationSnapshot(connection, transaction, version.Key.Sequence);
                var observation = ReadAnnotationObservation(connection, transaction, version.Key);
                if (current is null || current.Revision != version.Revision || current.Revision == long.MaxValue ||
                    current.SourceIdentity != version.SourceIdentity) throw AnnotationConflict();
                ValidateAnnotationObservation(current, observation);
                using var previousCommand = AnnotationCommand(connection, transaction, """
                    SELECT PreviousRevision FROM ResultAnnotationRevision WHERE Seq=$seq AND Revision=$revision AND CommandId=$command
                    """, ("$seq", version.Key.Sequence), ("$revision", version.Revision), ("$command", request.OriginalCommandId.ToString("D")));
                if (previousCommand.ExecuteScalar() is not long previousRevision || previousRevision < 0 || previousRevision != current.Revision - 1)
                    throw InvalidAnnotationData();
                var before = previousRevision == 0 ? null : ReadAnnotationSnapshot(connection, transaction, version.Key.Sequence, previousRevision);
                if (previousRevision != 0 && before is null) throw InvalidAnnotationData();
                if (before is not null) ValidateAnnotationObservation(before, observation);
                var after = ResultAnnotationContract.Copy(current with { Revision = checked(current.Revision + 1),
                    Mark = before?.Mark ?? ResultProcessingMark.None, Note = before?.Note ?? "", UpdatedAt = now });
                changes.Add(new(after, current.Revision));
            }
            return AppendAnnotations(transaction, request.CommandId, requestHash, now, request.OriginalCommandId, changes, cancellationToken);
        });
    }

    private ResultAnnotationReceipt CommitAnnotations(CancellationToken token, Func<SqliteTransaction, ResultAnnotationReceipt> action)
    {
        token.ThrowIfCancellationRequested();
        lock (gate)
        {
            ReadyWrite(); token.ThrowIfCancellationRequested();
            using var transaction = connection.BeginTransaction(deferred: false);
            try
            {
                var receipt = action(transaction);
                token.ThrowIfCancellationRequested();
                transaction.Commit();
                // After commit, return the durable receipt even if cancellation arrived.
                return receipt;
            }
            catch (Exception error)
            {
                Exception? cleanup = null;
                try { transaction.Rollback(); }
                catch (Exception rollback) { cleanup = rollback; error.Data["Annotation.Rollback"] = rollback; }
                try { transaction.Dispose(); }
                catch (Exception disposal) { cleanup ??= disposal; error.Data["Annotation.Dispose"] = disposal; }
                bool unsafeWriter;
                try { unsafeWriter = transaction.Connection is not null || SQLitePCL.raw.sqlite3_get_autocommit(connection.Handle!) == 0; }
                catch (Exception state) { unsafeWriter = true; cleanup ??= state; error.Data["Annotation.State"] = state; }
                if (cleanup is not null || unsafeWriter)
                {
                    var failure = new IOException("标记保存状态需要核对，请保留批次身份查询回执，不要另起批次重试。", error);
                    if (unsafeWriter) recoveryWriterFailure ??= failure;
                    throw failure;
                }
                throw;
            }
        }
    }

    private ResultAnnotationReceipt AppendAnnotations(SqliteTransaction transaction, Guid commandId, string requestHash,
        DateTimeOffset now, Guid? undoOf, List<AnnotationChange> changes, CancellationToken token)
    {
        Execute("""
            INSERT INTO ResultAnnotationCommand(CommandId,RequestHash,AppliedTicks,UndoOf,ItemCount)
            VALUES($command,$hash,$ticks,$undo,$count)
            """, transaction, ("$command", commandId.ToString("D")), ("$hash", requestHash), ("$ticks", now.UtcTicks),
            ("$undo", undoOf?.ToString("D")), ("$count", changes.Count));
        AppendAnnotationOrder(transaction, commandId);
        foreach (var change in changes)
        {
            token.ThrowIfCancellationRequested();
            var after = change.After;
            Execute("""
                INSERT INTO ResultAnnotationRevision(Seq,Revision,JobId,ItemId,SourceIdentity,SourceHash,Mark,Note,UpdatedTicks,CommandId,PreviousRevision)
                VALUES($seq,$revision,$job,$item,$source,$hash,$mark,$note,$ticks,$command,$previous);
                INSERT INTO ResultAnnotationCurrent(Seq,Revision) VALUES($seq,$revision)
                ON CONFLICT(Seq) DO UPDATE SET Revision=excluded.Revision;
                """, transaction, ("$seq", after.Key.Sequence), ("$revision", after.Revision), ("$job", after.Key.JobId),
                ("$item", after.Key.ItemId), ("$source", after.SourceIdentity), ("$hash", after.SourceHash),
                ("$mark", (int)after.Mark), ("$note", after.Note), ("$ticks", after.UpdatedAt.UtcTicks),
                ("$command", commandId.ToString("D")), ("$previous", change.PreviousRevision));
        }
        var receipt = ReadAnnotationReceipt(connection, transaction, commandId) ?? throw InvalidAnnotationData();
        if (receipt.RequestHash != requestHash || receipt.Items.Length != changes.Count) throw InvalidAnnotationData();
        return receipt;
    }

    private static ResultItem? ReadAnnotationObservation(SqliteConnection database, SqliteTransaction transaction, ResultAnnotationKey key)
    {
        using var command = AnnotationCommand(database, transaction,
            $"SELECT {Columns},c.Locations FROM CheckRecord c WHERE c.Seq=$seq AND c.JobId=$job AND c.ItemId=$item",
            ("$seq", key.Sequence), ("$job", key.JobId), ("$item", key.ItemId));
        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadItem(reader) : null;
    }

    private static ResultAnnotationSnapshot? ReadAnnotationSnapshot(SqliteConnection database, SqliteTransaction transaction, long sequence, long? revision = null, long? boundary = null)
    {
        if (revision is not null && boundary is not null) throw new ArgumentException("标记读取不能混用修订与提交范围。");
        var sql = boundary is not null
            ? $"SELECT {AnnotationColumns} FROM ResultAnnotationRevision a JOIN ResultAnnotationOrder o ON o.CommandId=a.CommandId WHERE a.Seq=$seq AND o.Ordinal<=$annotationBoundary ORDER BY a.Revision DESC LIMIT 1"
            : revision is null
            ? $"SELECT {AnnotationColumns} FROM ResultAnnotationCurrent p JOIN ResultAnnotationRevision a ON a.Seq=p.Seq AND a.Revision=p.Revision WHERE p.Seq=$seq"
            : $"SELECT {AnnotationColumns} FROM ResultAnnotationRevision a WHERE a.Seq=$seq AND a.Revision=$revision";
        using var command = AnnotationCommand(database, transaction, sql, ("$seq", sequence));
        if (revision is not null) command.Parameters.AddWithValue("$revision", revision.Value);
        if (boundary is not null) command.Parameters.AddWithValue("$annotationBoundary", boundary.Value);
        using var reader = command.ExecuteReader();
        if (!reader.Read())
        {
            reader.Close();
            if (revision is null && boundary is null)
            {
                using var pointer = AnnotationCommand(database, transaction, "SELECT 1 FROM ResultAnnotationCurrent WHERE Seq=$seq", ("$seq", sequence));
                if (pointer.ExecuteScalar() is not null) throw InvalidAnnotationData();
            }
            return null;
        }
        try
        {
            if (reader.GetInt64(9) is < 0 or > ResultAnnotationContract.MaximumNoteCharacters) throw InvalidAnnotationData();
            return ResultAnnotationContract.Copy(new ResultAnnotationSnapshot(new(reader.GetString(0), reader.GetString(1), reader.GetInt64(2)),
                reader.GetString(3), reader.GetInt64(4), (ResultProcessingMark)reader.GetInt32(5), reader.GetString(6),
                new DateTimeOffset(reader.GetInt64(7), TimeSpan.Zero), reader.IsDBNull(8) ? null : reader.GetString(8)));
        }
        catch (ArgumentException error) { throw new InvalidDataException("结果标记内容无效，原数据已保留。", error); }
    }

    private static ResultAnnotationReceipt? ReadAnnotationReceipt(SqliteConnection database, SqliteTransaction transaction, Guid commandId)
    {
        string hash; DateTimeOffset applied; Guid? undo; int count;
        try
        {
            using (var command = AnnotationCommand(database, transaction,
                "SELECT RequestHash,AppliedTicks,UndoOf,ItemCount FROM ResultAnnotationCommand WHERE CommandId=$id", ("$id", commandId.ToString("D"))))
            using (var reader = command.ExecuteReader())
            {
                if (!reader.Read()) return null;
                hash = reader.GetString(0); applied = new(reader.GetInt64(1), TimeSpan.Zero);
                undo = reader.IsDBNull(2) ? null : Guid.ParseExact(reader.GetString(2), "D");
                count = reader.GetInt32(3);
            }
            if (count is < 1 or > ResultAnnotationContract.MaximumMutationItems) throw InvalidAnnotationData();
            var items = new List<ResultAnnotationVersion>(count);
            using var versions = AnnotationCommand(database, transaction, """
                SELECT JobId,ItemId,Seq,SourceIdentity,Revision FROM ResultAnnotationRevision
                WHERE CommandId=$id ORDER BY ItemId COLLATE BINARY,Seq LIMIT 257
                """, ("$id", commandId.ToString("D")));
            using var rows = versions.ExecuteReader();
            while (rows.Read())
                items.Add(new(new(rows.GetString(0), rows.GetString(1), rows.GetInt64(2)), rows.GetString(3), rows.GetInt64(4)));
            if (items.Count != count) throw InvalidAnnotationData();
            return ResultAnnotationContract.Copy(new ResultAnnotationReceipt(commandId, hash, applied, items.ToArray(), undo));
        }
        catch (Exception error) when (error is ArgumentException or FormatException or OverflowException)
        { throw new InvalidDataException("结果标记回执无效，原数据已保留。", error); }
    }

    private static void ValidateAnnotationObservation(ResultAnnotationSnapshot annotation, ResultItem? observation)
    {
        if (observation is null || ResultAnnotationContract.Binding(annotation, observation) == ResultAnnotationBinding.ChangedObservation)
            throw InvalidAnnotationData();
    }

    private static ResultAnnotationReceipt RequireSameAnnotationCommand(ResultAnnotationReceipt receipt, string requestHash) =>
        receipt.RequestHash == requestHash ? receipt : throw new ResultAnnotationConflictException("相同批次身份对应了不同内容，原标记未覆盖。");

    private static ResultAnnotationConflictException AnnotationConflict() => new("结果或标记已变化，本批未应用。请刷新后重新选择。");
    private sealed record AnnotationChange(ResultAnnotationSnapshot After, long PreviousRevision);

    private static SqliteCommand AnnotationCommand(SqliteConnection database, SqliteTransaction? transaction, string sql,
        params (string Name, object? Value)[] parameters)
    {
        var command = database.CreateCommand(); command.Transaction = transaction; command.CommandText = sql;
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }
}

