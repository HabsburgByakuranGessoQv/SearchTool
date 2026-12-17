using Microsoft.Data.Sqlite;

namespace Search.Infrastructure.Persistence;

public sealed partial class SqliteResultStore
{
    private sealed partial class PathProjection
    {
        // v2 stores issue flags using the current historical-reason predicate.
        private const string MemoFileName = "path-query-cache-v2.bin";
        private static readonly (string Name, string Sql)[] MemoSchema =
        [
            ("PathProjectionMemo", """
                CREATE TABLE PathProjectionMemo(
                    Slot INTEGER PRIMARY KEY CHECK(Slot=1), JobId TEXT NOT NULL,
                    Boundary INTEGER NOT NULL, Population INTEGER NOT NULL, Oldest INTEGER NOT NULL,
                    Rows INTEGER NOT NULL, Bytes INTEGER NOT NULL, Digest BLOB NOT NULL
                ) STRICT
                """),
            ("invalidate_path_projection_insert", """
                CREATE TRIGGER invalidate_path_projection_insert AFTER INSERT ON CheckRecord
                BEGIN
                    DELETE FROM PathProjectionMemo WHERE JobId=NEW.JobId;
                END
                """),
            ("invalidate_path_projection_update", """
                CREATE TRIGGER invalidate_path_projection_update AFTER UPDATE ON CheckRecord
                BEGIN
                    DELETE FROM PathProjectionMemo WHERE JobId IN(OLD.JobId,NEW.JobId);
                END
                """),
            ("invalidate_path_projection_delete", """
                CREATE TRIGGER invalidate_path_projection_delete AFTER DELETE ON CheckRecord
                BEGIN
                    DELETE FROM PathProjectionMemo WHERE JobId=OLD.JobId;
                END
                """)
        ];

        internal static PathProjection? TryOpenMemo(SqliteConnection source, string directory,
            (string Job, long Boundary) key, long population)
        {
            FileStream? input = null;
            try
            {
                if (!ReadMemoSchema(source, null, out _)) return null;
                using var command = source.CreateCommand();
                command.CommandText = """
                    SELECT Oldest, Rows, Bytes, Digest FROM PathProjectionMemo
                    WHERE Slot=1 AND JobId=$job AND Boundary=$boundary AND Population=$population
                    """;
                command.Parameters.AddWithValue("$job", key.Job);
                command.Parameters.AddWithValue("$boundary", key.Boundary);
                command.Parameters.AddWithValue("$population", population);
                using var receipt = command.ExecuteReader();
                if (!receipt.Read()) return null;
                var oldest = receipt.GetInt64(0);
                var rows = receipt.GetInt64(1);
                var bytes = receipt.GetInt64(2);
                if (oldest < 0 || oldest > key.Boundary || rows < population || rows - population > MaximumOlderRevisions ||
                    bytes <= 0 || bytes > MaximumFileBytes || receipt.GetBytes(3, 0, null, 0, 0) != 32) return null;
                input = new FileStream(MemoPath(directory), FileMode.Open, FileAccess.Read, FileShare.Read,
                    1024 * 1024, FileOptions.SequentialScan);
                if (input.Length != bytes) return null;
                var memo = new PathProjection(input, rows, key.Boundary, oldest, receipt.GetFieldValue<byte[]>(3));
                input = null;
                return memo;
            }
            catch (Exception error) when (MemoError(error)) { return null; }
            finally { input?.Dispose(); }
        }

        internal static PathProjection? BuildWithMemo(string readConnection, string directory,
            (string Job, long Boundary) key, long population, CancellationToken token, ManualResetEventSlim? mayBuild = null)
        {
            if (token.IsCancellationRequested) return null;
            try { mayBuild?.Wait(token); }
            catch (OperationCanceledException) { return null; }
            PathProjection? projection = null;
            try
            {
                using (var writer = OpenMemoWriter(readConnection))
                {
                    var version = writer is null ? null : ReadDataVersion(writer);
                    projection = Build(readConnection, directory, key, population, token, mayBuild);
                    if (projection is null || token.IsCancellationRequested) return null;
                    if (writer is not null && version.HasValue)
                    {
                        var outcome = projection.PublishMemo(writer, version.Value, directory, key.Job, population, token, mayBuild);
                        if (outcome == Publication.UseSql || token.IsCancellationRequested) return null;
                        if (outcome == Publication.Committed)
                        {
                            // The publishing handle is closed. Release the delete-on-close copy even if reopening fails.
                            using var original = projection;
                            projection = null;
                            projection = TryOpenMemo(writer, directory, key, population);
                            if (projection is null || !original.HasSameReceipt(projection)) return null;
                        }
                    }
                }
                if (token.IsCancellationRequested) return null;
                var result = projection;
                projection = null;
                return result;
            }
            finally { projection?.Dispose(); }
        }

        private bool HasSameReceipt(PathProjection other) =>
            other.MatchesReceipt(rows, latest, oldest, length, digest);

        private bool MatchesReceipt(long expectedRows, long expectedLatest, long expectedOldest, long expectedLength,
            byte[] expectedDigest) => rows == expectedRows && latest == expectedLatest && oldest == expectedOldest &&
            length == expectedLength && digest.AsSpan().SequenceEqual(expectedDigest);

        private static SqliteConnection? OpenMemoWriter(string readConnection)
        {
            var options = new SqliteConnectionStringBuilder(readConnection)
                { Mode = SqliteOpenMode.ReadWrite, DefaultTimeout = 1 };
            var writer = new SqliteConnection(options.ConnectionString);
            var retained = false;
            try
            {
                writer.Open();
                using (var settings = writer.CreateCommand())
                {
                    settings.CommandText = "PRAGMA trusted_schema=OFF; PRAGMA synchronous=FULL;";
                    settings.ExecuteNonQuery();
                }
                if (ReadMemoSchema(writer, null, out _)) { retained = true; return writer; }
                using (var transaction = writer.BeginTransaction(deferred: false))
                {
                    if (!ReadMemoSchema(writer, transaction, out var existing))
                    {
                        if (existing != 0)
                        {
                            transaction.Rollback();
                            return null;
                        }
                        using var create = writer.CreateCommand();
                        create.Transaction = transaction;
                        foreach (var (_, sql) in MemoSchema)
                        {
                            create.CommandText = sql;
                            create.ExecuteNonQuery();
                        }
                    }
                    transaction.Commit();
                }
                retained = true;
                return writer;
            }
            catch (Exception error) when (MemoError(error)) { return null; }
            finally { if (!retained) writer.Dispose(); }
        }

        private static bool ReadMemoSchema(SqliteConnection source, SqliteTransaction? transaction, out int existing)
        {
            existing = 0;
            var matching = 0;
            using var command = source.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "SELECT sql FROM sqlite_schema WHERE name=$name";
            var name = command.Parameters.Add("$name", SqliteType.Text);
            foreach (var (objectName, sql) in MemoSchema)
            {
                name.Value = objectName;
                if (command.ExecuteScalar() is not string definition) continue;
                existing++;
                if (string.Equals(sql, definition, StringComparison.Ordinal)) matching++;
            }
            return matching == MemoSchema.Length;
        }

        private static long? ReadDataVersion(SqliteConnection source, SqliteTransaction? transaction = null)
        {
            try
            {
                using var command = source.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = "PRAGMA data_version";
                return command.ExecuteScalar() is long version ? version : null;
            }
            catch (SqliteException) { return null; }
        }

        private enum Publication { KeepWorkingCopy, Committed, UseSql }

        private Publication PublishMemo(SqliteConnection writer, long version, string directory, string job, long population,
            CancellationToken token, ManualResetEventSlim? mayBuild)
        {
            PathMemoPendingFile? ownedStage = null;
            FileStream? publishLock = null;
            var replaced = false;
            try
            {
                mayBuild?.Wait(token);
                if (ReadDataVersion(writer) != version) return Publication.UseSql;
                var destination = MemoPath(directory);
                publishLock = new FileStream(ValidateStorePath(destination + ".lock"), FileMode.OpenOrCreate,
                    FileAccess.Write, FileShare.None);
                var stage = ValidateStorePath(destination + "." + Guid.NewGuid().ToString("N") + ".pending");
                ownedStage = new PathMemoPendingFile(stage);
                var output = ownedStage.Stream;
                {
                    file.Position = 0;
                    var buffer = new byte[128 * 1024];
                    int read;
                    while ((read = file.Read(buffer)) != 0)
                    {
                        token.ThrowIfCancellationRequested();
                        mayBuild?.Wait(token);
                        output.Write(buffer, 0, read);
                    }
                    mayBuild?.Wait(token);
                    output.Flush(flushToDisk: true);
                }
                token.ThrowIfCancellationRequested();
                // Once the writer reservation is held, finish without waiting for any foreground reader.
                mayBuild?.Wait(token);
                using var transaction = writer.BeginTransaction(deferred: false);
                // Compare on the same connection. The writer reservation closes the gap between checking and publishing.
                if (token.IsCancellationRequested || ReadDataVersion(writer, transaction) != version ||
                    !ReadMemoSchema(writer, transaction, out _)) return Publication.UseSql;
                using var command = writer.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = """
                    INSERT OR REPLACE INTO PathProjectionMemo(Slot, JobId, Boundary, Population, Oldest, Rows, Bytes, Digest)
                    VALUES(1, $job, $boundary, $population, $oldest, $rows, $bytes, $digest)
                    """;
                command.Parameters.AddWithValue("$job", job);
                command.Parameters.AddWithValue("$boundary", latest);
                command.Parameters.AddWithValue("$population", population);
                command.Parameters.AddWithValue("$oldest", oldest);
                command.Parameters.AddWithValue("$rows", rows);
                command.Parameters.AddWithValue("$bytes", length);
                command.Parameters.AddWithValue("$digest", digest);
                command.ExecuteNonQuery();
                ownedStage.Publish(MemoPath(directory));
                replaced = true;
                transaction.Commit();
                return Publication.Committed;
            }
            catch (Exception error) when (MemoError(error) || error is OperationCanceledException)
            {
                // A renamed file alone does not establish that its SQLite receipt was committed.
                return !replaced && !token.IsCancellationRequested && ReadDataVersion(writer) == version
                    ? Publication.KeepWorkingCopy : Publication.UseSql;
            }
            finally
            {
                if (ownedStage is not null)
                    try { ownedStage.Dispose(); }
                    catch (Exception error) when (MemoError(error)) { }
                publishLock?.Dispose();
            }
        }

        private static string MemoPath(string directory) => ValidateStorePath(Path.Combine(directory, MemoFileName));

        private static bool MemoError(Exception error) => ProjectionError(error) ||
            error is SqliteException or ArgumentException or InvalidCastException;
    }
}
