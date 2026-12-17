using Microsoft.Data.Sqlite;

namespace Search.Infrastructure.Persistence;

public sealed partial class SqliteResultStore
{
    // Owned, additive tables. Immutable revisions retain notes needed for undo;
    // the pointer changes only with the complete command in one transaction.
    private static readonly (string Name, string Sql, int Columns, int Indexes)[] AnnotationTables =
    [
        ("ResultAnnotationCommand", """
            CREATE TABLE ResultAnnotationCommand(
                CommandId TEXT NOT NULL PRIMARY KEY,
                RequestHash TEXT NOT NULL CHECK(length(RequestHash)=64),
                AppliedTicks INTEGER NOT NULL CHECK(AppliedTicks>0),
                UndoOf TEXT UNIQUE REFERENCES ResultAnnotationCommand(CommandId),
                ItemCount INTEGER NOT NULL CHECK(ItemCount BETWEEN 1 AND 256)
            ) STRICT
            """, 5, 2),
        ("ResultAnnotationRevision", """
            CREATE TABLE ResultAnnotationRevision(
                Seq INTEGER NOT NULL REFERENCES CheckRecord(Seq),
                Revision INTEGER NOT NULL CHECK(Revision>0),
                JobId TEXT NOT NULL, ItemId TEXT NOT NULL,
                SourceIdentity TEXT NOT NULL CHECK(length(SourceIdentity)=64),
                SourceHash TEXT CHECK(SourceHash IS NULL OR length(SourceHash)=64),
                Mark INTEGER NOT NULL CHECK(Mark BETWEEN 0 AND 3),
                Note TEXT NOT NULL CHECK(length(Note)<=4096),
                UpdatedTicks INTEGER NOT NULL CHECK(UpdatedTicks>0),
                CommandId TEXT NOT NULL REFERENCES ResultAnnotationCommand(CommandId),
                PreviousRevision INTEGER NOT NULL CHECK(PreviousRevision>=0 AND PreviousRevision<Revision),
                PRIMARY KEY(Seq,Revision), UNIQUE(CommandId,Seq)
            ) STRICT
            """, 11, 2),
        ("ResultAnnotationCurrent", """
            CREATE TABLE ResultAnnotationCurrent(
                Seq INTEGER NOT NULL PRIMARY KEY REFERENCES CheckRecord(Seq),
                Revision INTEGER NOT NULL,
                FOREIGN KEY(Seq,Revision) REFERENCES ResultAnnotationRevision(Seq,Revision)
            ) STRICT
            """, 2, 0)
    ];

    private void UpgradeAnnotationSchema(SqliteTransaction transaction)
    {
        foreach (var (name, sql, _, _) in AnnotationTables)
        {
            using var existing = Command("SELECT type FROM sqlite_schema WHERE name=$name", transaction, ("$name", name));
            if (existing.ExecuteScalar() is null) Execute(sql + ";", transaction);
        }
        ValidateAnnotationSchema(transaction);
        Execute("PRAGMA user_version=33;", transaction);
    }

    private void ValidateAnnotationSchema(SqliteTransaction transaction) => ValidateAnnotationTables(AnnotationTables, transaction);

    private void ValidateAnnotationTables((string Name, string Sql, int Columns, int Indexes)[] tables, SqliteTransaction transaction)
    {
        static string Shape(string value) => string.Concat(value.Where(character => !char.IsWhiteSpace(character))).TrimEnd(';');
        foreach (var (name, expected, columns, indexes) in tables)
        {
            using (var command = Command("SELECT type,tbl_name,sql FROM sqlite_schema WHERE name=$name", transaction, ("$name", name)))
            using (var reader = command.ExecuteReader())
                if (!reader.Read() || reader.GetString(0) != "table" || reader.GetString(1) != name ||
                    reader.IsDBNull(2) || Shape(reader.GetString(2)) != Shape(expected) || reader.Read()) throw InvalidAnnotationData();
            using (var command = Command("SELECT schema,name,type,ncol,wr,strict FROM pragma_table_list($name)", transaction, ("$name", name)))
            using (var reader = command.ExecuteReader())
                if (!reader.Read() || reader.GetString(0) != "main" || reader.GetString(1) != name || reader.GetString(2) != "table" ||
                    reader.GetInt64(3) != columns || reader.GetInt64(4) != 0 || reader.GetInt64(5) != 1 || reader.Read()) throw InvalidAnnotationData();
            if (Convert.ToInt64(Scalar("SELECT count(*) FROM sqlite_schema WHERE type='trigger' AND tbl_name=$name", transaction, ("$name", name))) != 0)
                throw InvalidAnnotationData();
            using var indexCommand = Command("SELECT name,\"unique\",origin,partial FROM pragma_index_list($name)", transaction, ("$name", name));
            using var indexReader = indexCommand.ExecuteReader();
            var count = 0;
            while (indexReader.Read())
            {
                if (++count > indexes || !indexReader.GetString(0).StartsWith("sqlite_autoindex_" + name + "_", StringComparison.Ordinal) ||
                    indexReader.GetInt64(1) != 1 || indexReader.GetString(2) is not ("pk" or "u") || indexReader.GetInt64(3) != 0)
                    throw InvalidAnnotationData();
            }
            if (count != indexes) throw InvalidAnnotationData();
        }
    }

    private static InvalidDataException InvalidAnnotationData() => new("结果标记记录或表结构无效，原数据已保留。");
}

