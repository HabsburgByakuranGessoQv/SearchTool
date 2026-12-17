using Microsoft.Data.Sqlite;

namespace Search.Infrastructure.Persistence;

public sealed partial class SqliteResultStore
{
    // Explicit commit ordinals survive VACUUM and reopening. Timestamps and
    // implicit rowids are not durable boundaries for a frozen annotation view.
    private static readonly (string Name, string Sql, int Columns, int Indexes)[] AnnotationOrderTables =
    [
        ("ResultAnnotationOrder", """
            CREATE TABLE ResultAnnotationOrder(
                CommandId TEXT NOT NULL PRIMARY KEY REFERENCES ResultAnnotationCommand(CommandId),
                Ordinal INTEGER NOT NULL UNIQUE CHECK(Ordinal>0)
            ) STRICT
            """, 2, 2)
    ];

    private void UpgradeAnnotationOrderSchema(SqliteTransaction transaction)
    {
        using (var existing = Command("SELECT 1 FROM sqlite_schema WHERE name='ResultAnnotationOrder'", transaction))
            if (existing.ExecuteScalar() is not null) throw InvalidAnnotationData();
        Execute(AnnotationOrderTables[0].Sql + ";", transaction);
        // Version 33 had immutable commands but no external annotation boundary.
        // Assign existing commits a stable order once, without changing notes,
        // command IDs, receipts, current pointers or scan observations.
        Execute("""
            INSERT INTO ResultAnnotationOrder(CommandId,Ordinal)
            SELECT CommandId,row_number() OVER (ORDER BY rowid) FROM ResultAnnotationCommand;
            """, transaction);
        ValidateAnnotationOrderSchema(transaction);
        using (var order = Command("""
            SELECT 1 FROM ResultAnnotationRevision a
            JOIN ResultAnnotationRevision p ON p.Seq=a.Seq AND p.Revision=a.PreviousRevision
            JOIN ResultAnnotationOrder current ON current.CommandId=a.CommandId
            JOIN ResultAnnotationOrder previous ON previous.CommandId=p.CommandId
            WHERE current.Ordinal<=previous.Ordinal LIMIT 1
            """, transaction))
            if (order.ExecuteScalar() is not null) throw InvalidAnnotationData();
        Execute("PRAGMA user_version=34;", transaction);
    }

    private void ValidateAnnotationOrderSchema(SqliteTransaction transaction)
    {
        ValidateAnnotationTables(AnnotationOrderTables, transaction);
        using var command = Command("""
            SELECT (SELECT count(*) FROM ResultAnnotationCommand),
                   count(*),coalesce(min(Ordinal),0),coalesce(max(Ordinal),0)
            FROM ResultAnnotationOrder
            """, transaction);
        using var reader = command.ExecuteReader();
        if (!reader.Read()) throw InvalidAnnotationData();
        var count = reader.GetInt64(1);
        if (reader.GetInt64(0) != count || reader.GetInt64(2) != (count == 0 ? 0 : 1) || reader.GetInt64(3) != count)
            throw InvalidAnnotationData();
    }

    private void AppendAnnotationOrder(SqliteTransaction transaction, Guid commandId)
    {
        var current = ReadAnnotationBoundary(connection, transaction);
        if (current == long.MaxValue) throw new InvalidOperationException("标记历史已达到可保存上限，原记录保留。");
        Execute("INSERT INTO ResultAnnotationOrder(CommandId,Ordinal) VALUES($command,$ordinal)", transaction,
            ("$command", commandId.ToString("D")), ("$ordinal", current + 1));
    }

    private static long ReadAnnotationBoundary(SqliteConnection database, SqliteTransaction? transaction = null)
    {
        using var command = AnnotationCommand(database, transaction, "SELECT coalesce(max(Ordinal),0) FROM ResultAnnotationOrder");
        if (command.ExecuteScalar() is not long value || value < 0) throw InvalidAnnotationData();
        return value;
    }
}

