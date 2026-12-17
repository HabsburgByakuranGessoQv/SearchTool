using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Search.Application;
using Search.Contracts;

namespace Search.Infrastructure.Persistence;

public sealed partial class SqliteResultStore : IResultScopeStore
{
    private const string ScopeSchema = """
        CREATE TABLE IF NOT EXISTS ResultScope(
            Id TEXT NOT NULL PRIMARY KEY,SourceJobId TEXT NOT NULL REFERENCES Job(Id),
            Definition TEXT NOT NULL,ExpectedFingerprint TEXT NOT NULL,Fingerprint TEXT NOT NULL,
            StoredCount INTEGER NOT NULL DEFAULT 0,Sealed INTEGER NOT NULL DEFAULT 0 CHECK(Sealed IN(0,1)),
            Abandoned INTEGER NOT NULL DEFAULT 0 CHECK(Abandoned IN(0,1))
        ) STRICT;
        CREATE TABLE IF NOT EXISTS ResultScopeMember(
            ScopeId TEXT NOT NULL REFERENCES ResultScope(Id) ON DELETE CASCADE,
            Ordinal INTEGER NOT NULL CHECK(Ordinal>=0),ItemId TEXT NOT NULL,
            Seq INTEGER NOT NULL REFERENCES CheckRecord(Seq),Checkpoint TEXT,
            PRIMARY KEY(ScopeId,Ordinal),UNIQUE(ScopeId,ItemId)
        ) STRICT;
        """;
    private const string ScopeJobIndex = "CREATE INDEX IF NOT EXISTS ix_job_result_scope ON Job(ResultScopeId) WHERE ResultScopeId IS NOT NULL;";

    private sealed record ScopeState(string Id, ResultScopeDefinition Definition, string Expected, string Fingerprint,
        long StoredCount, bool Sealed, bool Abandoned)
    {
        internal bool LegacyRuleCounts { get; init; }
        internal bool LegacyTemplateCounts { get; init; }
        internal bool LegacyModernTemplateCounts { get; init; }
        internal bool LegacyMailProjection { get; init; }
        internal ResultScopeReference Reference => ResultScopeContract.Reference(Id, Definition, Expected);
        internal ResultScopeProgress Progress => new(Reference, StoredCount, Sealed);
    }

    private void EnsureResultScopeSchema(SqliteTransaction tx)
    {
        Execute(ScopeSchema, tx);
        using (var columns = Command("SELECT count(*) FROM pragma_table_info('Job') WHERE name='ResultScopeId'", tx))
            if (Convert.ToInt64(columns.ExecuteScalar(), CultureInfo.InvariantCulture) == 0)
                Execute("ALTER TABLE Job ADD COLUMN ResultScopeId TEXT REFERENCES ResultScope(Id);", tx);
        Execute(ScopeJobIndex, tx);
        ValidateResultScopeSchema(tx);
    }

    private void ValidateResultScopeSchema(SqliteTransaction? tx = null)
    {
        foreach (var name in new[] { "ResultScope", "ResultScopeMember" })
        {
            using var command = Command("SELECT sql FROM sqlite_schema WHERE type='table' AND name=$name", tx, ("$name", name));
            var sql = command.ExecuteScalar() as string ?? throw ScopeUnavailable();
            var expected = ScopeSchema.Split(';', StringSplitOptions.RemoveEmptyEntries).Single(value =>
                value.TrimStart().StartsWith("CREATE TABLE IF NOT EXISTS " + name + "(", StringComparison.Ordinal));
            static string Shape(string value) => string.Concat(value.Where(character => !char.IsWhiteSpace(character))).TrimEnd(';')
                .ToUpperInvariant().Replace("CREATETABLEIFNOTEXISTS", "CREATETABLE", StringComparison.Ordinal);
            if (Shape(sql) != Shape(expected)) throw ScopeUnavailable();
            using var triggers = Command("SELECT count(*) FROM sqlite_schema WHERE type='trigger' AND tbl_name=$name", tx, ("$name", name));
            if (Convert.ToInt64(triggers.ExecuteScalar(), CultureInfo.InvariantCulture) != 0) throw ScopeUnavailable();
        }
        using (var column = Command("SELECT type,\"notnull\",dflt_value,pk FROM pragma_table_info('Job') WHERE name='ResultScopeId'", tx))
        using (var reader = column.ExecuteReader())
            if (!reader.Read() || reader.GetString(0) != "TEXT" || reader.GetInt64(1) != 0 || !reader.IsDBNull(2) || reader.GetInt64(3) != 0 || reader.Read())
                throw ScopeUnavailable();
        if (Convert.ToInt64(Scalar("SELECT count(*) FROM pragma_foreign_key_list('Job') WHERE \"table\"='ResultScope' AND \"from\"='ResultScopeId' AND \"to\"='Id' AND on_delete='NO ACTION'", tx), CultureInfo.InvariantCulture) != 1)
            throw ScopeUnavailable();
        using var index = Command("SELECT sql FROM sqlite_schema WHERE type='index' AND name='ix_job_result_scope'", tx);
        static string IndexShape(string value) => string.Concat(value.Where(character => !char.IsWhiteSpace(character))).TrimEnd(';')
            .ToUpperInvariant().Replace("CREATEINDEXIFNOTEXISTS", "CREATEINDEX", StringComparison.Ordinal);
        if (index.ExecuteScalar() is not string indexSql || IndexShape(indexSql) != IndexShape(ScopeJobIndex)) throw ScopeUnavailable();
    }

    public ResultScopeProgress BeginResultScope(BeginResultScopeCommand command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command); StartControlContract.ValidateKey(command.CommandId);
        cancellationToken.ThrowIfCancellationRequested();
        lock (gate)
        {
            ReadyWrite();
            if (AcceptedScope(command.CommandId) is { } accepted) return accepted.Progress;
            if (StartWasCancelled(command.CommandId, null)) throw new StartCommandCanceledException(command.CommandId);
            ScopeCleanupHealthy();
        }
        var definition = ResultScopeContract.CopyDefinition(command.Definition);
        ResultScopeContract.ValidateFingerprint(command.Fingerprint);
        if (definition.Kind != ResultScopeKind.Selected && command.Fingerprint != ResultScopeContract.Seed(definition)) throw InvalidScope();
        // COUNT may scan many rows; neither the coordinator gate nor the writer gate is held here.
        if (definition.Kind != ResultScopeKind.Selected && CountScopeQuery(definition, cancellationToken) != definition.Count) throw ScopeUnavailable();
        lock (gate)
        {
            ReadyWrite();
            using var tx = connection.BeginTransaction(deferred: false);
            if (AcceptedScope(command.CommandId, tx) is { } accepted) { tx.Commit(); return accepted.Progress; }
            if (StartWasCancelled(command.CommandId, tx)) throw new StartCommandCanceledException(command.CommandId);
            ScopeCleanupHealthy();
            ValidateSourceJob(definition, tx);
            var prior = ReadScope(command.CommandId, tx, required: false);
            if (prior is not null)
            {
                if (prior.Abandoned || prior.Expected != command.Fingerprint || Json(prior.Definition) != Json(definition)) throw InvalidScope();
                tx.Commit(); return prior.Progress;
            }
            Execute("INSERT INTO ResultScope(Id,SourceJobId,Definition,ExpectedFingerprint,Fingerprint,StoredCount) VALUES($id,$source,$definition,$expected,$seed,$count)", tx,
                ("$id", command.CommandId), ("$source", definition.SourceJobId), ("$definition", Json(definition)),
                ("$expected", command.Fingerprint), ("$seed", ResultScopeContract.Seed(definition)),
                ("$count", definition.Kind == ResultScopeKind.Selected ? 0 : definition.Count));
            var result = ReadScope(command.CommandId, tx)!.Progress;
            cancellationToken.ThrowIfCancellationRequested(); tx.Commit(); return result;
        }
    }

    public ResultScopeProgress AppendResultScope(AppendResultScopeCommand command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command); StartControlContract.ValidateKey(command.CommandId);
        cancellationToken.ThrowIfCancellationRequested();
        lock (gate)
        {
            ReadyWrite();
            using var tx = connection.BeginTransaction(deferred: false);
            if (AcceptedScope(command.CommandId, tx) is { } accepted) { tx.Commit(); return accepted.Progress; }
            if (StartWasCancelled(command.CommandId, tx)) throw new StartCommandCanceledException(command.CommandId);
            ScopeCleanupHealthy();
            var state = ReadScope(command.CommandId, tx)!;
            var definition = state.Definition;
            if (state.Abandoned || definition.Kind != ResultScopeKind.Selected || command.StartOrdinal < 0 ||
                command.StartOrdinal % ResultScopeContract.BatchSize != 0 || command.StartOrdinal >= definition.Count || command.Members is null ||
                command.Members.Length != Math.Min(ResultScopeContract.BatchSize, definition.Count - command.StartOrdinal) ||
                JsonSerializer.SerializeToUtf8Bytes(command, Protocol.Json).Length > ResultScopeContract.MaximumAppendBytes) throw InvalidScope();
            var members = command.Members.ToArray(); string? previous = null;
            foreach (var member in members)
            {
                ResultScopeContract.ValidateMember(member, definition.Boundary);
                if (previous is not null && StringComparer.Ordinal.Compare(previous, member.ItemId) >= 0) throw InvalidScope();
                previous = member.ItemId;
            }
            ValidateSourceJob(definition, tx);
            if (command.StartOrdinal < state.StoredCount)
            {
                if (members.Length > state.StoredCount - command.StartOrdinal) throw InvalidScope();
                using var query = Command("SELECT ItemId,Seq FROM ResultScopeMember WHERE ScopeId=$id AND Ordinal>=$start AND Ordinal<$end ORDER BY Ordinal", tx,
                    ("$id", state.Id), ("$start", command.StartOrdinal), ("$end", command.StartOrdinal + members.Length));
                using var reader = query.ExecuteReader();
                foreach (var member in members)
                    if (!reader.Read() || reader.GetString(0) != member.ItemId || reader.GetInt64(1) != member.Sequence) throw InvalidScope();
                if (reader.Read()) throw InvalidScope(); reader.Close(); tx.Commit(); return state.Progress;
            }
            if (state.Sealed || command.StartOrdinal != state.StoredCount) throw InvalidScope();
            if (state.StoredCount != 0)
            {
                using var last = Command("SELECT ItemId FROM ResultScopeMember WHERE ScopeId=$id AND Ordinal=$ordinal", tx,
                    ("$id", state.Id), ("$ordinal", state.StoredCount - 1));
                if (last.ExecuteScalar() is not string lastId || StringComparer.Ordinal.Compare(lastId, members[0].ItemId) >= 0) throw InvalidScope();
            }
            var nextFingerprint = ResultScopeContract.AppendFingerprint(state.Fingerprint, state.StoredCount, members);
            for (var index = 0; index < members.Length; index++)
            {
                cancellationToken.ThrowIfCancellationRequested(); var member = members[index];
                using var fact = Command("SELECT 1 FROM CheckRecord WHERE JobId=$job AND ItemId=$item AND Seq=$seq", tx,
                    ("$job", definition.SourceJobId), ("$item", member.ItemId), ("$seq", member.Sequence));
                if (fact.ExecuteScalar() is null) throw ScopeUnavailable();
                Execute("INSERT INTO ResultScopeMember(ScopeId,Ordinal,ItemId,Seq,Checkpoint) VALUES($id,$ordinal,$item,$seq,$checkpoint)", tx,
                    ("$id", state.Id), ("$ordinal", state.StoredCount + index), ("$item", member.ItemId), ("$seq", member.Sequence),
                    ("$checkpoint", index == members.Length - 1 ? nextFingerprint : null));
            }
            Execute("UPDATE ResultScope SET StoredCount=$count,Fingerprint=$hash WHERE Id=$id", tx,
                ("$count", state.StoredCount + members.Length),
                ("$hash", nextFingerprint), ("$id", state.Id));
            var result = ReadScope(state.Id, tx)!.Progress;
            cancellationToken.ThrowIfCancellationRequested(); tx.Commit(); return result;
        }
    }

    public ResultScopeReference SealResultScope(SealResultScopeCommand command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command); StartControlContract.ValidateKey(command.CommandId);
        cancellationToken.ThrowIfCancellationRequested();
        lock (gate)
        {
            ReadyWrite();
            using var tx = connection.BeginTransaction(deferred: false);
            if (AcceptedScope(command.CommandId, tx) is { } accepted) { tx.Commit(); return accepted.Reference; }
            if (StartWasCancelled(command.CommandId, tx)) throw new StartCommandCanceledException(command.CommandId);
            ScopeCleanupHealthy();
            var state = ReadScope(command.CommandId, tx)!;
            ValidateSourceJob(state.Definition, tx);
            if (state.Abandoned || state.StoredCount != state.Definition.Count || state.Fingerprint != state.Expected) throw InvalidScope();
            Execute("UPDATE ResultScope SET Sealed=1 WHERE Id=$id", tx, ("$id", state.Id));
            cancellationToken.ThrowIfCancellationRequested(); tx.Commit(); return state.Reference;
        }
    }

    public ResultScopeReference GetResultScope(string id, CancellationToken cancellationToken = default)
    {
        StartControlContract.ValidateKey(id); cancellationToken.ThrowIfCancellationRequested();
        queryGate.Wait(cancellationToken);
        try
        {
            Ready();
            using var registration = cancellationToken.Register(() => SQLitePCL.raw.sqlite3_interrupt(queryConnection.Handle!));
            using var command = QueryCommand("""
                SELECT s.SourceJobId,s.Definition,s.ExpectedFingerprint,s.Fingerprint,s.StoredCount,s.Sealed,s.Abandoned,
                    length(s.Definition),j.LastSequence
                FROM ResultScope s LEFT JOIN Job j ON j.Id=s.SourceJobId WHERE s.Id=$id
                """, ("$id", id));
            using var reader = command.ExecuteReader();
            if (!reader.Read()) throw ScopeUnavailable();
            var state = ReadScopeState(reader, id); ValidateSealedScope(state);
            if (reader.GetValue(8) is not long sequence || sequence < state.Definition.Boundary) throw ScopeUnavailable();
            cancellationToken.ThrowIfCancellationRequested();
            return state.Reference;
        }
        catch (SqliteException error) when (error.SqliteErrorCode == 9 && cancellationToken.IsCancellationRequested)
        { throw new OperationCanceledException(cancellationToken); }
        finally { queryGate.Release(); }
    }

    public ResultScopeMemberPage ReadResultScopePage(string id, long afterOrdinal, int pageSize = ResultScopeContract.BatchSize,
        CancellationToken cancellationToken = default)
    {
        StartControlContract.ValidateKey(id); cancellationToken.ThrowIfCancellationRequested();
        if (afterOrdinal < -1 || pageSize is < 1 or > ResultScopeContract.BatchSize) throw InvalidScope();
        ScopeState state;
        lock (gate) { Ready(); state = ReadScope(id)!; ValidateSealedScope(state); ValidateSourceJob(state.Definition); }
        queryGate.Wait(cancellationToken);
        var projectionPaused = false;
        try
        {
            Ready();
            if (state.Definition.Filter is not null || state.Definition.TextFilters is { Length: > 0 } || state.Definition.AnnotationFilter is not null || state.Definition.IssueGroup is not null)
            { pathProjectionMayBuild.Reset(); projectionPaused = true; }
            using var registration = cancellationToken.Register(() => SQLitePCL.raw.sqlite3_interrupt(queryConnection.Handle!));
            using var snapshot = state.Definition.Kind == ResultScopeKind.Selected ? queryConnection.BeginTransaction(deferred: true) : null;
            var parameters = new List<(string, object?)> { ("$after", afterOrdinal) };
            string sql;
            if (state.Definition.Kind == ResultScopeKind.Selected)
            {
                parameters.Add(("$id", id)); parameters.Add(("$job", state.Definition.SourceJobId));
                sql = $"SELECT m.Ordinal,c.ItemId,c.Seq,c.Path,c.IsDirectory,c.ArchiveMemberJson,c.MailAttachmentJson FROM ResultScopeMember m LEFT JOIN CheckRecord c ON c.Seq=m.Seq AND c.ItemId=m.ItemId AND c.JobId=$job WHERE m.ScopeId=$id AND m.Ordinal>$after ORDER BY m.Ordinal LIMIT {pageSize + 1}";
            }
            else
            {
                var virtualCandidates = HasVirtualFolderCandidates(state.Definition.SourceJobId, state.Definition.Boundary, state.Definition.Folders, cancellationToken);
                var where = ScopeWhere(state.Definition, parameters, state.LegacyRuleCounts, state.LegacyTemplateCounts, state.LegacyModernTemplateCounts, virtualCandidates, state.LegacyMailProjection);
                var candidates = SparseScopeRuleCandidates(state.Definition, parameters, cancellationToken);
                var index = candidates is null ? "INDEXED BY ix_check_sequence" : "NOT INDEXED";
                if (candidates is not null) where += " AND c.Seq IN(" + candidates + ")";
                else if (state.Definition.Folders.Length == 1 && state.Definition.Count <= 512)
                {
                    var folderParameters = parameters.Where(parameter => parameter.Item1 is "$job" or "$folder0" or "$upper0").ToArray();
                    using var probe = ScopeQueryCommand("SELECT count(*) FROM (SELECT 1 FROM CheckRecord c INDEXED BY ix_check_path WHERE c.JobId=$job AND " + FolderPathBounds(1, virtualCandidates) + " LIMIT 513)", null, folderParameters);
                    var folderCandidates = Convert.ToInt64(probe.ExecuteScalar(), CultureInfo.InvariantCulture);
                    cancellationToken.ThrowIfCancellationRequested();
                    if (folderCandidates <= 512) { index = "INDEXED BY ix_check_path"; where += " AND " + FolderPathBounds(1, virtualCandidates); }
                }
                sql = $"SELECT c.Seq,c.ItemId,c.Seq,c.Path,c.IsDirectory,c.ArchiveMemberJson,c.MailAttachmentJson FROM CheckRecord c {index} WHERE {where} AND c.Seq>$after ORDER BY c.Seq LIMIT {pageSize + 1}";
            }
            var rows = new List<(long Cursor, ResultScopeMember Item)>();
            using (var command = ScopeQueryCommand(sql, snapshot, parameters.ToArray()))
            using (var reader = command.ExecuteReader())
                while (reader.Read())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (reader.IsDBNull(1)) throw ScopeUnavailable();
                    var cursor = reader.GetInt64(0);
                    if (state.Definition.Kind == ResultScopeKind.Selected && cursor != afterOrdinal + rows.Count + 1) throw ScopeUnavailable();
                    var itemId = reader.GetString(1);
                    var path = reader.GetString(3);
                    var isDirectory = ReadIsDirectory(reader.GetInt64(4));
                    var archive = ReadArchiveMember(reader, 5);
                    if (archive is not null)
                    {
                        try { archive = ArchiveMemberContract.Copy(archive); }
                        catch (ArgumentException error) { throw ScopeUnavailable(error); }
                        if (isDirectory || archive.ContainerPath != path || ArchiveMemberContract.ResultId(archive) != itemId) throw ScopeUnavailable();
                    }
                    var mail = ReadMailAttachment(reader, 6);
                    if (mail is not null)
                    {
                        try { mail = MailAttachmentContract.Copy(mail); _ = MailAttachmentContract.Describe(mail); }
                        catch (ArgumentException error) { throw ScopeUnavailable(error); }
                        if (archive is not null || isDirectory || mail.MessagePath != path || MailAttachmentContract.ResultId(mail) != itemId)
                            throw ScopeUnavailable();
                    }
                    rows.Add((cursor, new ResultScopeMember(itemId, reader.GetInt64(2), path, isDirectory, archive) { MailAttachment = mail }));
                }
            long? next = rows.Count > pageSize ? rows[pageSize - 1].Cursor : null;
            var returned = rows.Take(pageSize).ToArray();
            if (snapshot is not null)
            {
                var available = state.Definition.Count - 1 - afterOrdinal;
                if (available < 0 || rows.Count != Math.Min(pageSize + 1, available)) throw ScopeUnavailable();
                foreach (var batch in returned.Select(row => row.Cursor / ResultScopeContract.BatchSize).Distinct())
                    VerifyScopeMemberBatch(state, batch * ResultScopeContract.BatchSize, snapshot, cancellationToken);
                snapshot.Commit();
            }
            cancellationToken.ThrowIfCancellationRequested();
            return new(returned.Select(row => row.Item).ToArray(), next);
        }
        catch (SqliteException error) when (error.SqliteErrorCode == 9 && cancellationToken.IsCancellationRequested)
        { throw new OperationCanceledException(cancellationToken); }
        finally { if (projectionPaused) pathProjectionMayBuild.Set(); queryGate.Release(); }
    }

    private void VerifyScopeMemberBatch(ScopeState state, long start, SqliteTransaction snapshot, CancellationToken token)
    {
        var expectedCount = checked((int)Math.Min(ResultScopeContract.BatchSize, state.Definition.Count - start));
        if (expectedCount < 1) throw ScopeUnavailable();
        string previous = ResultScopeContract.Seed(state.Definition);
        if (start != 0)
        {
            using var prior = ScopeQueryCommand("SELECT Checkpoint FROM ResultScopeMember WHERE ScopeId=$id AND Ordinal=$ordinal", snapshot,
                ("$id", state.Id), ("$ordinal", start - 1));
            previous = prior.ExecuteScalar() as string ?? throw ScopeUnavailable();
            ResultScopeContract.ValidateFingerprint(previous);
        }
        var members = new ResultMemberReference[expectedCount];
        string? checkpoint = null;
        using (var command = ScopeQueryCommand("SELECT Ordinal,ItemId,Seq,Checkpoint FROM ResultScopeMember WHERE ScopeId=$id AND Ordinal>=$start AND Ordinal<$end ORDER BY Ordinal", snapshot,
            ("$id", state.Id), ("$start", start), ("$end", start + expectedCount)))
        using (var reader = command.ExecuteReader())
        {
            for (var index = 0; index < members.Length; index++)
            {
                token.ThrowIfCancellationRequested();
                if (!reader.Read() || reader.GetInt64(0) != start + index) throw ScopeUnavailable();
                var member = new ResultMemberReference(reader.GetString(1), reader.GetInt64(2));
                ResultScopeContract.ValidateMember(member, state.Definition.Boundary);
                if (index > 0 && StringComparer.Ordinal.Compare(members[index - 1].ItemId, member.ItemId) >= 0) throw ScopeUnavailable();
                members[index] = member;
                if (index == members.Length - 1) checkpoint = reader.IsDBNull(3) ? null : reader.GetString(3);
                else if (!reader.IsDBNull(3)) throw ScopeUnavailable();
            }
            if (reader.Read()) throw ScopeUnavailable();
        }
        if (checkpoint is null || ResultScopeContract.AppendFingerprint(previous, start, members) != checkpoint ||
            start + members.Length == state.Definition.Count && checkpoint != state.Expected) throw ScopeUnavailable();
    }

    private SqliteCommand ScopeQueryCommand(string sql, SqliteTransaction? snapshot, params (string Name, object? Value)[] parameters)
    {
        var command = QueryCommand(sql, parameters); command.Transaction = snapshot; return command;
    }

    private ScopeState? AcceptedScope(string commandId, SqliteTransaction? tx = null)
    {
        using var command = Command("SELECT ResultScopeId FROM Job WHERE CommandId=$command", tx, ("$command", commandId));
        var value = command.ExecuteScalar();
        if (value is null) return null;
        if (value is not string id) throw new InvalidOperationException("此操作已经受理，请确认原扫描状态。");
        var state = ReadScope(id, tx)!; ValidateSealedScope(state); return state;
    }

    private ScopeState? ReadScope(string id, SqliteTransaction? tx = null, bool required = true)
    {
        using var command = Command("SELECT SourceJobId,Definition,ExpectedFingerprint,Fingerprint,StoredCount,Sealed,Abandoned,length(Definition) FROM ResultScope WHERE Id=$id", tx, ("$id", id));
        using var reader = command.ExecuteReader();
        if (!reader.Read()) { if (!required) return null; throw ScopeUnavailable(); }
        var state = ReadScopeState(reader, id);
        reader.Close();
        using var compatibility = Command("SELECT 1 FROM LegacyCountScope WHERE ScopeId=$id", tx, ("$id", id));
        var legacyRules = compatibility.ExecuteScalar() is not null;
        using var templates = Command("SELECT 1 FROM LegacyTemplateCountScope WHERE ScopeId=$id", tx, ("$id", id));
        var legacyTemplates = templates.ExecuteScalar() is not null;
        using var modernTemplates = Command("SELECT 1 FROM LegacyModernTemplateCountScope WHERE ScopeId=$id", tx, ("$id", id));
        var legacyModernTemplates = modernTemplates.ExecuteScalar() is not null;
        using var mailProjection = Command("SELECT 1 FROM LegacyMailProjectionScope WHERE ScopeId=$id", tx, ("$id", id));
        return state with { LegacyRuleCounts = legacyRules, LegacyTemplateCounts = legacyTemplates,
            LegacyModernTemplateCounts = legacyModernTemplates, LegacyMailProjection = mailProjection.ExecuteScalar() is not null };
    }
    private static ScopeState ReadScopeState(SqliteDataReader reader, string id)
    {
        if (reader.GetInt64(7) > ResultScopeContract.MaximumDefinitionBytes) throw ScopeUnavailable();
        ResultScopeDefinition definition;
        try { definition = ResultScopeContract.CopyDefinition(JsonSerializer.Deserialize<ResultScopeDefinition>(reader.GetString(1), Protocol.Json)!); }
        catch (Exception error) when (error is JsonException or ArgumentException) { throw ScopeUnavailable(error); }
        var expected = reader.GetString(2); var fingerprint = reader.GetString(3);
        ResultScopeContract.ValidateFingerprint(expected); ResultScopeContract.ValidateFingerprint(fingerprint);
        var count = reader.GetInt64(4);
        if (reader.GetString(0) != definition.SourceJobId || count < 0 || count > definition.Count || reader.GetInt64(5) is < 0 or > 1 || reader.GetInt64(6) is < 0 or > 1)
            throw ScopeUnavailable();
        if ((definition.Kind != ResultScopeKind.Selected || count == 0) && fingerprint != ResultScopeContract.Seed(definition)) throw ScopeUnavailable();
        return new(id, definition, expected, fingerprint, count, reader.GetInt64(5) != 0, reader.GetInt64(6) != 0);
    }
    private static void ValidateSealedScope(ScopeState state)
    { if (!state.Sealed || state.Abandoned || state.StoredCount != state.Definition.Count || state.Fingerprint != state.Expected) throw ScopeUnavailable(); }
    private void ValidateSourceJob(ResultScopeDefinition definition, SqliteTransaction? tx = null)
    {
        using var command = Command("SELECT LastSequence FROM Job WHERE Id=$id", tx, ("$id", definition.SourceJobId));
        if (command.ExecuteScalar() is not long sequence || sequence < definition.Boundary) throw ScopeUnavailable();
        ValidateAnnotationFilterBoundary(definition.AnnotationFilter, connection, tx);
    }
    private long CountScopeQuery(ResultScopeDefinition definition, CancellationToken token)
    {
        queryGate.Wait(token);
        var projectionPaused = false;
        try
        {
            Ready();
            ValidateAnnotationFilterBoundary(definition.AnnotationFilter, queryConnection);
            if (definition.Filter is not null || definition.TextFilters is { Length: > 0 } || definition.AnnotationFilter is not null || definition.IssueGroup is not null)
            { pathProjectionMayBuild.Reset(); projectionPaused = true; }
            using var registration = token.Register(() => SQLitePCL.raw.sqlite3_interrupt(queryConnection.Handle!));
            var parameters = new List<(string, object?)>();
            var virtualCandidates = HasVirtualFolderCandidates(definition.SourceJobId, definition.Boundary, definition.Folders, token);
            var where = ScopeWhere(definition, parameters, virtualCandidates: virtualCandidates);
            var candidates = SparseScopeRuleCandidates(definition, parameters, token);
            if (candidates is not null) where += " AND c.Seq IN(" + candidates + ")";
            if (definition.Folders.Length != 0)
                where += " AND " + FolderPathBounds(definition.Folders.Length, virtualCandidates);
            var index = candidates is null ? "INDEXED BY ix_check_path" : "NOT INDEXED";
            using var command = QueryCommand("SELECT count(*) FROM CheckRecord c " + index + " WHERE " + where, parameters.ToArray());
            var count = Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture); token.ThrowIfCancellationRequested(); return count;
        }
        catch (SqliteException error) when (error.SqliteErrorCode == 9 && token.IsCancellationRequested) { throw new OperationCanceledException(token); }
        finally { if (projectionPaused) pathProjectionMayBuild.Set(); queryGate.Release(); }
    }

    private string? SparseScopeRuleCandidates(ResultScopeDefinition definition, List<(string, object?)> parameters, CancellationToken token)
    {
        if (definition.RuleIds.Length == 0) return null;
        var names = string.Join(',', Enumerable.Range(0, definition.RuleIds.Length).Select(i => "$rule" + i));
        var candidates = $"SELECT r.Seq FROM RuleCheck r INDEXED BY ix_rule_match WHERE r.RuleId IN({names}) AND r.MatchState=0 AND r.Seq>=(SELECT min(first.Seq) FROM CheckRecord first INDEXED BY ix_check_sequence WHERE first.JobId=$job) AND r.Seq<=$boundary";
        var probeParameters = parameters.Where(parameter => parameter.Item1 is "$job" or "$boundary" || parameter.Item1.StartsWith("$rule", StringComparison.Ordinal)).ToArray();
        using var probe = QueryCommand("SELECT count(*) FROM (" + candidates + " LIMIT 513)", probeParameters);
        var count = Convert.ToInt64(probe.ExecuteScalar(), CultureInfo.InvariantCulture);
        token.ThrowIfCancellationRequested();
        return count <= 512 ? candidates : null;
    }

    // The exact folder predicates remain authoritative; these bounds only narrow the path index.
    private static string FolderPathBounds(int count, bool virtualCandidates)
    {
        var lower = count == 1 ? "$folder0" : "min(" + string.Join(',', Enumerable.Range(0, count).Select(i => "$folder" + i + " COLLATE BINARY")) + ")";
        var upper = count == 1 ? "$upper0" : "max(" + string.Join(',', Enumerable.Range(0, count).Select(i => "$upper" + i + " COLLATE BINARY")) + ")";
        var envelope = $"c.Path>={lower} COLLATE BINARY AND c.Path<{upper} COLLATE BINARY";
        return virtualCandidates ? $"(({envelope}) OR c.MailAttachmentJson IS NOT NULL OR c.ArchiveMemberJson IS NOT NULL)" : envelope;
    }

    private static string ScopeWhere(ResultScopeDefinition definition, List<(string, object?)> parameters, bool legacyRuleCounts = false,
        bool legacyTemplateCounts = false, bool legacyModernTemplateCounts = false, bool virtualCandidates = false, bool legacyMailProjection = false)
    {
        parameters.Add(("$job", definition.SourceJobId)); parameters.Add(("$boundary", definition.Boundary));
        var where = ValidAtBoundary + (definition.View switch
        {
            ResultView.Found => " AND c.MatchState=0", ResultView.Undetermined => " AND c.MatchState=2",
            ResultView.Issues => " AND " + IssueExpression + "=1", ResultView.All => "", _ => throw InvalidScope()
        });
        if (definition.IssueGroup is { } group) where += " AND " + IssueGroupWhere(group, parameters);
        var pathSearch = legacyMailProjection ? "CASE WHEN c.MailAttachmentJson IS NULL THEN c.PathSearch ELSE coalesce((SELECT p.PathSearch FROM LegacyMailProjection p WHERE p.Seq=c.Seq),c.PathSearch) END" : "c.PathSearch";
        if (definition.Filter is not null && definition.Extensions.Length != 1) { where += " AND instr(" + pathSearch + ",$filter)>0"; parameters.Add(("$filter", definition.Filter)); }
        if (definition.Extensions.Length != 0)
        {
            var names = definition.Extensions.Select((value, index) => { var name = "$ext" + index; parameters.Add((name, value)); return name; });
            where += " AND c.Extension IN(" + string.Join(',', names) + ")";
        }
        if (definition.Filter is not null && definition.Extensions.Length == 1) { where += " AND instr(" + pathSearch + ",$filter)>0"; parameters.Add(("$filter", definition.Filter)); }
        if (definition.Folders.Length != 0)
        {
            var parts = definition.Folders.Select((folder, index) =>
            {
                var name = "$folder" + index; var prefix = "$prefix" + index; var upper = "$upper" + index;
                var start = Path.EndsInDirectorySeparator(folder) ? folder : folder + Path.DirectorySeparatorChar;
                parameters.Add((name, folder)); parameters.Add((prefix, start)); parameters.Add((upper, start[..^1] + "]"));
                var physical = $"c.Path={name} COLLATE BINARY OR(c.Path>={prefix} COLLATE BINARY AND c.Path<{upper} COLLATE BINARY)";
                var contained = virtualCandidates ? $" OR (c.MailAttachmentJson IS NOT NULL AND mail_folder_contains(c.Path,c.MailAttachmentJson,{name})) OR (c.ArchiveMemberJson IS NOT NULL AND archive_folder_contains(c.Path,c.ArchiveMemberJson,{name}))" : "";
                return "(" + physical + contained + ")";
            });
            where += " AND (" + string.Join(" OR ", parts) + ")";
        }
        if (definition.RuleIds.Length != 0)
        {
            var names = definition.RuleIds.Select((value, index) => { var name = "$rule" + index; parameters.Add((name, value)); return name; });
            where += " AND EXISTS(SELECT 1 FROM RuleCheck r WHERE r.Seq=c.Seq AND r.MatchState=0 AND r.RuleId IN(" + string.Join(',', names) + "))";
        }
        return where + ResultRangeWhere(definition.Range, parameters, legacyRuleCounts, legacyTemplateCounts, legacyModernTemplateCounts) + ResultTextFilterWhere(definition.TextFilters, parameters, legacyMailProjection) +
            AnnotationFilterWhere(definition.AnnotationFilter, parameters);
    }
    private static string Json<T>(T value) => JsonSerializer.Serialize(value, Protocol.Json);
    private static ArgumentException InvalidScope() => new("结果范围无效或不完整，请重新选择。");
    private static InvalidDataException ScopeUnavailable(Exception? inner = null) => new("原结果范围不可用或记录不完整，请重新选择。", inner);
}
