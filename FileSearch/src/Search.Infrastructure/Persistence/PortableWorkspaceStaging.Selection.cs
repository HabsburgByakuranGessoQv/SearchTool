using System.Text.Json;
using Search.Contracts;

namespace Search.Infrastructure.Persistence;

public sealed partial class PortableWorkspaceStaging
{
    // Membership is checked only against snapshot rows in this detached package.
    // A later version, history row or matching live task ID never substitutes.
    public PortableViewSelection ReadViewSelection(PortableViewSelection input, CancellationToken token = default)
    {
        var request = PortableViewSelectionContract.Copy(input);
        gate.Wait(token);
        try
        {
            Ready();
            using var interruption = token.Register(() => SQLitePCL.raw.sqlite3_interrupt(connection.Handle!));
            PortableWorkspaceSession session;
            using (var metadata = Command("SELECT Payload FROM Session WHERE JobId=$job", null, ("$job", request.JobId)))
                session = Decode(metadata.ExecuteScalar() as byte[] ?? throw new KeyNotFoundException("保存包中没有此会话。")).Session
                    ?? throw Invalid("会话内容不完整。");
            request = PortableViewSelectionContract.Copy(request, session.Boundary);
            var found = new List<ResultMemberReference>(request.Members.Length);
            foreach (var batch in request.Members.Chunk(ResultScopeContract.BatchSize))
            {
                token.ThrowIfCancellationRequested();
                using var command = Command("""
                    SELECT r.ItemId,r.Seq FROM json_each($members) AS m
                    JOIN Record AS r ON r.JobId=$job AND r.Seq=json_extract(m.value,'$.sequence')
                        AND r.ItemId=json_extract(m.value,'$.itemId') AND r.Role=0
                    ORDER BY CAST(m.key AS INTEGER)
                    """, null, ("$job", request.JobId), ("$members", JsonSerializer.Serialize(batch, Protocol.Json)));
                using var reader = command.ExecuteReader();
                while (ReadNext(reader, token)) found.Add(new(reader.GetString(0), reader.GetInt64(1)));
            }
            var result = PortableViewSelectionContract.Validate(new(request.ViewId, request.JobId, found.ToArray()), request, session.Boundary);
            token.ThrowIfCancellationRequested();
            return result;
        }
        catch (Microsoft.Data.Sqlite.SqliteException error) when (error.SqliteErrorCode == 9 && token.IsCancellationRequested)
        { throw new OperationCanceledException("会话所选记录读取已取消。", error, token); }
        finally { gate.Release(); }
    }
}
