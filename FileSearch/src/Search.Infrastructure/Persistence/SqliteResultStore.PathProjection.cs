using System.Buffers;
using System.Buffers.Binary;
using System.ComponentModel;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Search.Contracts;

namespace Search.Infrastructure.Persistence;

public sealed partial class SqliteResultStore
{
    private const long MinimumPathProjectionRows = 100_000;
    private readonly CancellationTokenSource pathProjectionStopping = new();
    private readonly ManualResetEventSlim pathProjectionMayBuild = new(initialState: true, spinCount: 0);
    // Accessed only under queryGate. The worker uses independent connections.
    private (string Job, long Boundary)? pathProjectionKey;
    private (string Job, long Boundary)? rejectedPathMemoKey;
    private Task<PathProjection?>? pathProjection;
    private sealed class ProjectionDeferredException : Exception;
    private sealed class ProjectionBusyException : Exception;

    private PathProjection? GetPathProjection(PageRequest request, long boundary, long latest, JobStatus status,
        long population)
    {
        if (!OperatingSystem.IsWindows() || population < MinimumPathProjectionRows || !SupportsPathProjection(request))
            return null;
        if (pathProjectionKey is { } cached && cached.Job == request.JobId && boundary <= cached.Boundary)
        {
            if (pathProjection is { IsFaulted: true } deferred && deferred.Exception is { } errors &&
                errors.InnerExceptions.All(error => error is ProjectionDeferredException)) DropPathProjection();
            else return pathProjection is { IsCompletedSuccessfully: true } && pathProjection.Result is { } ready &&
                ready.Covers(boundary) ? ready : null;
        }
        if (boundary != latest || status is JobStatus.Queued or JobStatus.Running or JobStatus.Pausing or
            JobStatus.Paused or JobStatus.Stopping || pathProjection is { IsCompleted: false }) return null;

        var key = (request.JobId, boundary);
        DropPathProjection();
        pathProjectionKey = key;
        var connectionString = queryConnection.ConnectionString;
        var directory = Path.GetDirectoryName(queryConnection.DataSource)!;
        if (rejectedPathMemoKey != key && PathProjection.TryOpenMemo(queryConnection, directory, key, population) is { } saved)
        {
            pathProjection = Task.FromResult<PathProjection?>(saved);
            return saved;
        }
        var token = pathProjectionStopping.Token;
        Task<PathProjection?> Start() => Task.Run(() => RetryDeferredProjection(
            () => PathProjection.BuildWithMemo(connectionString, directory, key, population, token, pathProjectionMayBuild),
            pathProjectionMayBuild, token));
        if (ExecutionContext.IsFlowSuppressed()) pathProjection = Start();
        else { using (ExecutionContext.SuppressFlow()) pathProjection = Start(); }
        return null;
    }

    private static bool SupportsPathProjection(PageRequest request) =>
        request.Cursor is null && request.Folders is not { Length: > 0 } && request.RuleIds is not { Length: > 0 } &&
        request.Range is not ({ HasHits: true } or { HasCreatedDate: true } or { HasAccessedDate: true }) &&
        request.AnnotationFilter is null && request.IssueGroup is null;

    private static T? RetryDeferredProjection<T>(Func<T?> build, ManualResetEventSlim mayBuild, CancellationToken token) where T : class
    {
        while (!token.IsCancellationRequested)
        {
            try { return build(); }
            catch (ProjectionDeferredException)
            {
                // The abandoned reader has released its SQLite snapshot.
                // Resume automatically when the foreground query finishes.
                mayBuild.Wait(token);
            }
            catch (ProjectionBusyException)
            {
                mayBuild.Wait(token);
                if (token.WaitHandle.WaitOne(500)) token.ThrowIfCancellationRequested();
            }
        }
        return null;
    }

    private void DropPathProjection()
    {
        var previous = pathProjection;
        pathProjectionKey = null;
        pathProjection = null;
        if (previous is { IsCompletedSuccessfully: true }) previous.Result?.Dispose();
        else if (previous is { IsFaulted: true }) _ = previous.Exception;
    }

    private void RejectPathProjection()
    {
        rejectedPathMemoKey = pathProjectionKey;
        DropPathProjection();
    }

    private void StopPathProjection()
    {
        pathProjectionStopping.Cancel();
        try { pathProjection?.GetAwaiter().GetResult(); }
        catch (Exception error) when (error is not OutOfMemoryException) { }
        finally
        {
            DropPathProjection();
            pathProjectionStopping.Dispose();
            pathProjectionMayBuild.Dispose();
        }
    }

    private bool ReadProjectedPage(PackedHits hits, string where, List<(string, object?)> parameters,
        List<ResultItem> rows, CancellationToken token)
    {
        if (hits.Sequences.Length == 0) return true;
        using var command = QueryCommand($"""
            SELECT {Columns},'[]' FROM json_each($sequences) j
            CROSS JOIN CheckRecord c ON c.Seq=CAST(j.value AS INTEGER) WHERE {where} ORDER BY j.key
            """, parameters.Append(("$sequences", (object?)JsonSerializer.Serialize(hits.Sequences))).ToArray());
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            token.ThrowIfCancellationRequested();
            rows.Add(ReadItem(reader));
        }
        if (ProjectionPageMatches(hits.Sequences, rows)) return true;
        rows.Clear();
        RejectPathProjection();
        return false;
    }

    private static bool ProjectionPageMatches(long[] sequences, List<ResultItem> rows)
    {
        if (rows.Count != sequences.Length) return false;
        var seen = new HashSet<long>();
        for (var index = 0; index < sequences.Length; index++)
            if (sequences[index] <= 0 || !seen.Add(sequences[index]) || rows[index].Sequence != sequences[index]) return false;
        return true;
    }

    private sealed record PackedHits(long Total, long[] Sequences);

    private sealed partial class PathProjection(FileStream file, long rows, long latest, long oldest, byte[] digest) : IDisposable
    {
        private const int BlockBytes = 32 * 1024;
        private const int MaximumRowBytes = 512 * 1024;
        private const long MaximumFileBytes = 128L * 1024 * 1024;
        private const int MaximumOlderRevisions = 50_000;
        private const int MaximumNullReasonRecords = 50_000;
        private const int RecentSequenceSpan = 2048;
        private const int SizeOffset = 17;
        private const int ModifiedOffset = 25;
        private const int ClosedOffset = 33;
        private const int RowHeaderBytes = 41;
        private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);
        private static readonly byte[] DirectoryExtension = Encoding.UTF8.GetBytes(DirectoryExtensionKey);
        private readonly long length = file.Length;

        internal static PathProjection? Build(string connectionString, string directory, (string Job, long Boundary) key,
            long population, CancellationToken token, ManualResetEventSlim? mayBuild = null)
        {
            var projection = BuildWindow(connectionString, directory, key, population, oldest: 0, token, mayBuild);
            var recent = Math.Max(0, key.Boundary - RecentSequenceSpan);
            return projection ?? (recent > 0 && !token.IsCancellationRequested
                ? BuildWindow(connectionString, directory, key, population, recent, token, mayBuild)
                : null);
        }

        private static PathProjection? BuildWindow(string connectionString, string directory, (string Job, long Boundary) key,
            long population, long oldest, CancellationToken token, ManualResetEventSlim? mayBuild)
        {
            FileStream? output = null;
            try
            {
                token.ThrowIfCancellationRequested();
                mayBuild?.Wait(token);
                var path = ValidateStorePath(Path.Combine(directory, $"path-query-{Guid.NewGuid():N}.tmp"));
                output = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1024 * 1024,
                    FileOptions.SequentialScan | FileOptions.DeleteOnClose);
                using var codec = new PathBlockCompression(encode: true);
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                using var source = new SqliteConnection(connectionString);
                source.Open();
                using var interrupt = token.Register(() => SQLitePCL.raw.sqlite3_interrupt(source.Handle!));
                using var command = source.CreateCommand();
                command.CommandText = "PRAGMA query_only=ON; PRAGMA trusted_schema=OFF; PRAGMA cache_size=-8192;";
                command.ExecuteNonQuery();
                command.CommandText = "PRAGMA encoding";
                if (command.ExecuteScalar() is not "UTF-8") return null;
                using var snapshot = source.BeginTransaction(deferred: true);
                command.Transaction = snapshot;
                command.Parameters.AddWithValue("$job", key.Job);
                command.Parameters.AddWithValue("$boundary", key.Boundary);
                command.Parameters.AddWithValue("$oldest", oldest);
                const string records = "c.JobId=$job AND c.Seq<=$boundary AND(c.NextSeq IS NULL OR c.NextSeq>$oldest)";
                // Read the extra issue flag in sequence order, then stream the covering path index.
                command.CommandText = $"""
                    SELECT c.Seq,({IssueCoverage} AND {NullIssueReason})
                    FROM CheckRecord c INDEXED BY ix_check_sequence WHERE {records} ORDER BY c.Seq
                    """;
                var nullReasons = ReadNullIssueSequences(command, token, mayBuild);
                var issue = nullReasons is null ? IssueExpression : $"({IssueCoverage} AND ({IndexedIssueReasons}))";
                // Changes committed after the projected boundary cannot affect any boundary it covers.
                command.CommandText = $"""
                    SELECT c.Seq,c.MatchState,{issue},CAST(c.Extension AS BLOB),CAST(c.PathSearch AS BLOB),
                           c.Size,c.ModifiedTicks,CASE WHEN c.NextSeq<=$boundary THEN c.NextSeq ELSE 0 END
                    FROM CheckRecord c INDEXED BY ix_check_path
                    WHERE {records}
                    ORDER BY c.Path,c.ItemId,c.Seq
                    """;
                var block = new ArrayBufferWriter<byte>(BlockBytes);
                var encoded = new byte[BlockBytes * 2 + 128];
                long count = 0, latestPopulation = 0;
                int revisions = 0;
                using (var reader = command.ExecuteReader())
                    while (reader.Read())
                    {
                        token.ThrowIfCancellationRequested();
                        if ((count & 255) == 0) WaitForReader(mayBuild, token, 2000);
                        if (reader.Handle is not { } statement) return null;
                        // SQLite owns these BLOB spans. Copy them before the next Read; neither column is converted again.
                        var extension = SQLitePCL.raw.sqlite3_column_blob(statement, 3);
                        var search = SQLitePCL.raw.sqlite3_column_blob(statement, 4);
                        _ = StrictUtf8.GetCharCount(extension);
                        _ = StrictUtf8.GetCharCount(search);
                        var extensionBytes = extension.Length;
                        var searchBytes = search.Length;
                        var rowBytes = checked(RowHeaderBytes + extensionBytes + searchBytes);
                        if (rowBytes > MaximumRowBytes) return null;
                        if (block.WrittenCount != 0 && block.WrittenCount + rowBytes > BlockBytes) Flush();
                        var row = block.GetSpan(rowBytes)[..rowBytes];
                        var sequence = reader.GetInt64(0);
                        BinaryPrimitives.WriteInt64LittleEndian(row, sequence);
                        var match = reader.GetByte(1);
                        if (match > 2) return null;
                        row[8] = (byte)(match | (reader.GetBoolean(2) || nullReasons?.Contains(sequence) == true ? 4 : 0));
                        BinaryPrimitives.WriteInt32LittleEndian(row[9..], extensionBytes);
                        BinaryPrimitives.WriteInt32LittleEndian(row[13..], searchBytes);
                        BinaryPrimitives.WriteInt64LittleEndian(row[SizeOffset..], reader.GetInt64(5));
                        BinaryPrimitives.WriteInt64LittleEndian(row[ModifiedOffset..], reader.GetInt64(6));
                        var closed = reader.GetInt64(7);
                        if (closed != 0 && (closed <= oldest || closed > key.Boundary || ++revisions > MaximumOlderRevisions))
                            return null;
                        BinaryPrimitives.WriteInt64LittleEndian(row[ClosedOffset..], closed);
                        if (closed == 0) latestPopulation++;
                        extension.CopyTo(row[RowHeaderBytes..]);
                        search.CopyTo(row[(RowHeaderBytes + extensionBytes)..]);
                        block.Advance(rowBytes);
                        count++;
                    }
                if (block.WrittenCount != 0) Flush();
                token.ThrowIfCancellationRequested();
                if (latestPopulation != population) return null;
                mayBuild?.Wait(token);
                output.Flush();
                var projection = new PathProjection(output, count, key.Boundary, oldest, hash.GetHashAndReset());
                output = null;
                return projection;

                void Flush()
                {
                    var capacity = block.WrittenCount * 2 + 128;
                    if (encoded.Length < capacity) Array.Resize(ref encoded, capacity);
                    var size = codec.Transform(block.WrittenSpan, encoded);
                    if (output!.Position + 8 + size > MaximumFileBytes) throw new InvalidDataException("路径缓存过大。");
                    Span<byte> header = stackalloc byte[8];
                    BinaryPrimitives.WriteInt32LittleEndian(header, block.WrittenCount);
                    BinaryPrimitives.WriteInt32LittleEndian(header[4..], size);
                    output.Write(header);
                    output.Write(encoded.AsSpan(0, size));
                    hash.AppendData(header);
                    hash.AppendData(encoded.AsSpan(0, size));
                    block.Clear();
                }
            }
            catch (SqliteException error) when (error.SqliteErrorCode is 5 or 6)
            {
                token.ThrowIfCancellationRequested();
                throw new ProjectionBusyException();
            }
            catch (Exception error) when (ProjectionError(error) || error is SqliteException or OperationCanceledException)
            { return null; }
            finally { output?.Dispose(); }
        }

        private static HashSet<long>? ReadNullIssueSequences(SqliteCommand command, CancellationToken token, ManualResetEventSlim? mayBuild)
        {
            var matches = new HashSet<long>();
            using var reader = command.ExecuteReader();
            var rows = 0L;
            while (reader.Read())
            {
                token.ThrowIfCancellationRequested();
                if ((rows++ & 255) == 0) WaitForReader(mayBuild, token, 2000);
                if (reader.GetBoolean(1) && matches.Add(reader.GetInt64(0)) && matches.Count > MaximumNullReasonRecords)
                    return null;
            }
            return matches;
        }

        private static void WaitForReader(ManualResetEventSlim? mayBuild, CancellationToken token, int maximumWaitMilliseconds)
        {
            if (mayBuild is not null && !mayBuild.Wait(maximumWaitMilliseconds, token))
                throw new ProjectionDeferredException();
        }

        internal bool Covers(long boundary) => boundary >= oldest && boundary <= latest;

        internal PackedHits? Read(PageRequest request, string filter, string[] extensions, long population, CancellationToken token,
            NameMatches? names = null)
        {
            try
            {
                if (!SupportsPathProjection(request) || request.Boundary is not { } boundary || !Covers(boundary) || file.Length != length)
                    return null;
                if (names is null && request.TextFilters?.Any(value => value.Field == ResultTextField.Name) == true) return null;
                file.Position = 0;
                var search = Encoding.UTF8.GetBytes(filter);
                var types = Array.ConvertAll(extensions, Encoding.UTF8.GetBytes);
                var folders = (request.TextFilters ?? []).Where(value => value.Field == ResultTextField.Folder)
                    .Select(value => (value.Relation, Terms: Array.ConvertAll(value.Terms, Encoding.UTF8.GetBytes))).ToArray();
                var take = request.PageSize + 1;
                var first = new long[take];
                var decoded = new byte[BlockBytes];
                var encoded = new byte[BlockBytes * 2 + 128];
                long total = 0, scanned = 0, visible = 0;
                using var codec = new PathBlockCompression(encode: false);
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                Span<byte> header = stackalloc byte[8];
                while (file.Position < length)
                {
                    token.ThrowIfCancellationRequested();
                    file.ReadExactly(header);
                    var raw = BinaryPrimitives.ReadInt32LittleEndian(header);
                    var size = BinaryPrimitives.ReadInt32LittleEndian(header[4..]);
                    if (raw is <= 0 or > MaximumRowBytes || size <= 0 || size > raw * 2 + 128 || size > length - file.Position)
                        return null;
                    if (encoded.Length < size) Array.Resize(ref encoded, size);
                    if (decoded.Length < raw) Array.Resize(ref decoded, raw);
                    var bytes = encoded.AsSpan(0, size);
                    file.ReadExactly(bytes);
                    hash.AppendData(header);
                    hash.AppendData(bytes);
                    var block = decoded.AsSpan(0, raw);
                    if (codec.Transform(bytes, block) != raw) return null;
                    while (!block.IsEmpty)
                    {
                        if (block.Length < RowHeaderBytes) return null;
                        var extension = BinaryPrimitives.ReadInt32LittleEndian(block[9..]);
                        var path = BinaryPrimitives.ReadInt32LittleEndian(block[13..]);
                        if (extension < 0 || path < 0 || extension > block.Length - RowHeaderBytes ||
                            path > block.Length - RowHeaderBytes - extension) return null;
                        var sequence = BinaryPrimitives.ReadInt64LittleEndian(block);
                        var closed = BinaryPrimitives.ReadInt64LittleEndian(block[ClosedOffset..]);
                        if (sequence <= boundary && (closed == 0 || closed > boundary))
                        {
                            visible++;
                            var flags = block[8];
                            var match = flags & 3;
                            var issue = (flags & 4) != 0;
                            var inView = request.View switch
                            {
                                ResultView.Found => match == 0, ResultView.Undetermined => match == 2,
                                ResultView.Issues => issue, ResultView.All => true,
                                _ => (request.IncludeAll || match is 0 or 2) && (!request.IssuesOnly || issue)
                            };
                            var extensionValue = block.Slice(RowHeaderBytes, extension);
                            var displayPath = block.Slice(RowHeaderBytes + extension, path);
                            if (inView && (names is null || names.Contains(sequence)) && HasType(types, extensionValue) &&
                                displayPath.IndexOf(search) >= 0 && MatchesRange(request.Range, block, extensionValue) &&
                                (folders.Length == 0 || MatchesFolder(folders, displayPath, extensionValue.SequenceEqual(DirectoryExtension))))
                            {
                                if (total < take || request.Descending)
                                    first[(int)(total % take)] = sequence;
                                total++;
                            }
                        }
                        block = block[(RowHeaderBytes + extension + path)..];
                        scanned++;
                    }
                }
                token.ThrowIfCancellationRequested();
                if (scanned != rows || visible != population || !hash.GetHashAndReset().AsSpan().SequenceEqual(digest)) return null;
                var count = (int)Math.Min(total, take);
                var page = request.Descending ? Enumerable.Range(0, count).Select(i => first[(int)((total - 1 - i) % take)]).ToArray()
                    : first[..count];
                return new PackedHits(total, page);
            }
            catch (Exception error) when (ProjectionError(error)) { return null; }
        }

        private static bool MatchesFolder((ResultTextRelation Relation, byte[][] Terms)[] filters, ReadOnlySpan<byte> path, bool directory)
        {
            var folder = DisplayFolder(path, directory);
            foreach (var (relation, terms) in filters)
            {
                var requireAll = relation == ResultTextRelation.All;
                var matched = requireAll;
                foreach (var term in terms)
                {
                    var contains = folder.IndexOf(term) >= 0;
                    if (contains == requireAll) continue;
                    matched = contains;
                    break;
                }
                if (relation == ResultTextRelation.Exclude ? matched : !matched) return false;
            }
            return true;
        }

        private static ReadOnlySpan<byte> DisplayFolder(ReadOnlySpan<byte> path, bool directory)
        {
            if (path.IsEmpty) return [];
            // The drive-root check uses UTF-16 positions in the SQLite function.
            if (path[0] >= 128 || directory && path.Length <= 5 && !Ascii.IsValid(path))
            {
                var folder = ResultDisplayFolder(StrictUtf8.GetString(path), directory ? 1 : 0);
                return path[..StrictUtf8.GetByteCount(folder)];
            }
            if (directory && path.Length > 3 && path[^1] is (byte)'\\' or (byte)'/') path = path[..^1];
            var end = path.LastIndexOfAny((byte)'\\', (byte)'/');
            if (end < 0) return [];
            if (end == 2 && path[1] == (byte)':') return directory && path.Length == 3 ? [] : path[..3];
            return path[..end];
        }

        private static bool HasType(byte[][] types, ReadOnlySpan<byte> extension)
        {
            if (types.Length == 0) return true;
            foreach (var type in types) if (extension.SequenceEqual(type)) return true;
            return false;
        }

        private static bool MatchesRange(ResultFilterRange? range, ReadOnlySpan<byte> block, ReadOnlySpan<byte> extension)
        {
            if (range is null) return true;
            if (range.HasSize)
            {
                var size = BinaryPrimitives.ReadInt64LittleEndian(block[SizeOffset..]);
                // Only directory facts have the non-extension key "*", including recovery copies.
                if (extension.SequenceEqual(DirectoryExtension) || size < (range.MinimumBytes ?? 0) ||
                    size > (range.MaximumBytes ?? long.MaxValue))
                    return false;
            }
            if (!range.HasDate) return true;
            var modified = BinaryPrimitives.ReadInt64LittleEndian(block[ModifiedOffset..]);
            return modified > 0 && modified >= (range.ModifiedFromTicks ?? 0) &&
                modified <= (range.ModifiedThroughTicks ?? long.MaxValue);
        }

        private static bool ProjectionError(Exception error) => error is IOException or InvalidDataException or
            UnauthorizedAccessException or Win32Exception or DllNotFoundException or EntryPointNotFoundException or
            System.Security.SecurityException or OverflowException or DecoderFallbackException;

        public void Dispose()
        {
            try { file.Dispose(); }
            catch (IOException) { }
        }
    }
}
