using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;
using Search.Contracts;

namespace Search.Infrastructure.Persistence;

public sealed partial class SqliteResultStore
{
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record HistoryCursor([property: JsonRequired] int Version, [property: JsonRequired] long MaximumRowId,
        [property: JsonRequired] int Size, [property: JsonRequired] string? AfterStarted, [property: JsonRequired] string? AfterId);

    public HistoryPage QueryHistory(HistoryRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.PageSize is < 1 or > 100) throw new ArgumentException("历史每页只能显示1至100项。");
        cancellationToken.ThrowIfCancellationRequested();
        queryGate.Wait(cancellationToken);
        try
        {
            Ready();
            using var registration = cancellationToken.Register(() => SQLitePCL.raw.sqlite3_interrupt(queryConnection.Handle!));
            try { return QueryHistoryCore(request, cancellationToken); }
            catch (SqliteException error) when (error.SqliteErrorCode == 9 && cancellationToken.IsCancellationRequested)
            { throw new OperationCanceledException("历史读取已取消。", error, cancellationToken); }
        }
        finally { queryGate.Release(); }
    }

    private HistoryPage QueryHistoryCore(HistoryRequest request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        long maximum;
        using (var command = QueryCommand("SELECT coalesce(max(rowid),0) FROM Job"))
            maximum = Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
        token.ThrowIfCancellationRequested();
        var state = request.Cursor is null ? new HistoryCursor(1, maximum, request.PageSize, null, null)
            : DecodeHistoryCursor(request.Cursor, request.PageSize, maximum);
        if (state.AfterId is not null)
        {
            using var anchor = QueryCommand("SELECT Started FROM Job WHERE Id=$id AND rowid<=$upper",
                ("$id", state.AfterId), ("$upper", state.MaximumRowId));
            if (anchor.ExecuteScalar() is not string started || !StringComparer.Ordinal.Equals(started, state.AfterStarted))
                throw new ArgumentException("历史翻页信息已失效，请更新记录。");
        }
        var parameters = new List<(string, object?)> { ("$upper", state.MaximumRowId), ("$take", request.PageSize + 1) };
        string after = "";
        if (state.AfterId is not null)
        {
            after = " AND (Started<$started OR (Started=$started AND Id>$id))";
            parameters.Add(("$started", state.AfterStarted)); parameters.Add(("$id", state.AfterId));
        }
        var rows = new List<(JobSummary Summary, string Started)>();
        // Membership is fixed by insertion order, not wall-clock time. No Job DELETE/VACUUM occurs;
        // adding either requires invalidating these cursors or introducing a stable creation sequence.
        using (var command = QueryCommand($"""
            WITH page AS MATERIALIZED(
                SELECT rowid AS RowKey,Started,Id FROM Job INDEXED BY ix_job_started
                WHERE rowid<=$upper{after} ORDER BY Started DESC,Id ASC LIMIT $take)
            SELECT j.Id,page.Started,j.Status,j.Processed,j.Matches,j.Issues,j.Undetermined,j.Request
            FROM page JOIN Job j ON j.rowid=page.RowKey ORDER BY page.Started DESC,page.Id ASC
            """, parameters.ToArray()))
        using (var reader = command.ExecuteReader())
            while (reader.Read())
            {
                token.ThrowIfCancellationRequested();
                string started = reader.GetString(1);
                using var document = JsonDocument.Parse(reader.GetString(7), new JsonDocumentOptions { MaxDepth = Protocol.Json.MaxDepth });
                var location = HistoryLocation(document.RootElement);
                var summary = new JobSummary(reader.GetString(0), DateTimeOffset.ParseExact(started, "O", CultureInfo.InvariantCulture),
                    (JobStatus)reader.GetInt32(2), location,
                    reader.GetInt64(3), reader.GetInt64(4), reader.GetInt64(5), reader.GetInt64(6))
                {
                    DisplaySummary = request.IncludeDisplaySummary && rows.Count < request.PageSize
                        ? HistoryDisplaySummary.TryCreate(document.RootElement, location) : null
                };
                rows.Add((summary, started));
            }
        token.ThrowIfCancellationRequested();
        bool more = rows.Count > request.PageSize;
        string? next = null;
        if (more)
        {
            rows.RemoveAt(rows.Count - 1);
            var last = rows[^1];
            next = EncodeHistoryCursor(state with { AfterStarted = last.Started, AfterId = last.Summary.Id });
        }
        var result = new HistoryPage(rows.Select(row => row.Summary).ToArray(), EncodeHistoryCursor(state), next);
        token.ThrowIfCancellationRequested();
        return result;
    }

    private static HistoryCursor DecodeHistoryCursor(string text, int pageSize, long currentMaximum)
    {
        if (text.Length is 0 or > 4096) throw new ArgumentException("历史翻页信息无效，请更新记录。");
        try
        {
            var state = JsonSerializer.Deserialize<HistoryCursor>(Convert.FromBase64String(text), Protocol.Json);
            if (state is null || state.Version != 1 || state.Size != pageSize || state.MaximumRowId < 0 || state.MaximumRowId > currentMaximum ||
                (state.AfterStarted is null) != (state.AfterId is null) ||
                state.AfterId is not null && (state.MaximumRowId == 0 || string.IsNullOrWhiteSpace(state.AfterId) || state.AfterId.Length > 256 ||
                    state.AfterStarted!.Length > 40 || !DateTimeOffset.TryParseExact(state.AfterStarted, "O", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)))
                throw new ArgumentException("历史翻页信息无效，请更新记录。");
            return state;
        }
        catch (Exception error) when (error is FormatException or JsonException)
        { throw new ArgumentException("历史翻页信息无效，请更新记录。", error); }
    }

    private static string EncodeHistoryCursor(HistoryCursor state) => Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(state, Protocol.Json));

    private static string HistoryLocation(JsonElement request)
    {
        if (request.TryGetProperty("resultScope", out var scope) && scope.ValueKind != JsonValueKind.Null)
        {
            if (scope.GetRawText().Length > 2048) throw new InvalidDataException("历史记录中的结果范围无法读取。");
            var reference = JsonSerializer.Deserialize<ResultScopeReference>(scope.GetRawText(), Protocol.Json)
                ?? throw new InvalidDataException("历史记录中的结果范围无法读取。");
            return ResultScopeContract.Describe(ResultScopeContract.CopyReference(reference));
        }
        if (!request.TryGetProperty("roots", out var roots) || roots.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("历史记录中的扫描位置无法读取。");
        var text = new StringBuilder(241);
        foreach (var root in roots.EnumerateArray())
        {
            if (root.ValueKind != JsonValueKind.String) throw new InvalidDataException("历史记录中的扫描位置无法读取。");
            if (text.Length > 0) text.Append('、');
            var value = root.GetString()!;
            int remaining = 241 - text.Length;
            text.Append(value.AsSpan(0, Math.Min(value.Length, remaining)));
            if (text.Length > 240)
            {
                int length = char.IsHighSurrogate(text[238]) && char.IsLowSurrogate(text[239]) ? 238 : 239;
                text.Length = length; return text.Append('…').ToString();
            }
        }
        return text.ToString();
    }
}
