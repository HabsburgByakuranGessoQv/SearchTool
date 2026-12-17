using Microsoft.Data.Sqlite;
using Search.Contracts;

namespace Search.Infrastructure.Persistence;

public sealed partial class SqliteResultStore
{
    public StartReceipt GetStartReceipt(string commandId) => GetStartReceipt(commandId,CancellationToken.None);

    public StartReceipt GetStartReceipt(string commandId,CancellationToken cancellationToken)
    {
        StartControlContract.ValidateKey(commandId);
        return QueryRecheckInput(cancellationToken,()=>
        {
            // One SQL snapshot, using exact keys rather than the bounded history view.
            using var command=QueryCommand("""
                SELECT 0 AS Kind,Id FROM Job WHERE CommandId=$command
                UNION ALL SELECT 1,NULL FROM StartCancellation WHERE CommandId=$command
                ORDER BY Kind LIMIT 1
                """,("$command",commandId));
            using var reader=command.ExecuteReader();
            var result=!reader.Read()?new StartReceipt(commandId,StartReceiptState.Unknown):
                reader.GetInt32(0)==0?Receipt(commandId,reader.GetString(1)):
                new StartReceipt(commandId,StartReceiptState.Cancelled);
            cancellationToken.ThrowIfCancellationRequested();return result;
        });
    }

    public StartReceipt CancelStart(string commandId)
    {
        StartControlContract.ValidateKey(commandId);
        lock(gate)
        {
            ReadyWrite();
            using var tx=connection.BeginTransaction(deferred:false);
            // Do not parse Request: even a damaged payload must not hide a committed identity.
            using var existing=Command("SELECT Id FROM Job WHERE CommandId=$command",tx,("$command",commandId));
            var jobId=existing.ExecuteScalar() as string;
            if(jobId is not null)
            {
                var accepted=Receipt(commandId,jobId);
                tx.Commit();
                return accepted;
            }
            if(StartWasCancelled(commandId,tx))
            {
                var pending=AbandonResultScope(commandId,tx);
                tx.Commit();
                if(pending) ScheduleScopeCleanup();
                return new(commandId,StartReceiptState.Cancelled);
            }
            Execute("INSERT INTO StartCancellation(CommandId) VALUES($command);",tx,("$command",commandId));
            if(!StartWasCancelled(commandId,tx)) throw InvalidStartCancellationSchema();
            var cleanup=AbandonResultScope(commandId,tx);
            tx.Commit();
            if(cleanup) ScheduleScopeCleanup();
            return new(commandId,StartReceiptState.Cancelled);
        }
    }

    private static StartReceipt Receipt(string commandId,string jobId)=>
        StartControlContract.Validate(new(commandId,StartReceiptState.Accepted,jobId),commandId);

    private bool StartWasCancelled(string commandId,SqliteTransaction? tx)=>
        Convert.ToInt64(Scalar("SELECT EXISTS(SELECT 1 FROM StartCancellation WHERE CommandId=$command)",tx,("$command",commandId)))!=0;

    private void EnsureStartCancellationSchema(SqliteTransaction tx)
    {
        // Historical test fixtures may lower only the version marker of a healthy current database.
        Execute("CREATE TABLE IF NOT EXISTS StartCancellation(CommandId TEXT NOT NULL PRIMARY KEY) STRICT;",tx);
        ValidateStartCancellationSchema(tx);
    }

    private void ValidateStartCancellationSchema(SqliteTransaction? tx=null)
    {
        // Column metadata cannot expose an extra CHECK or other SQL behavior on this product-owned table.
        string sql;
        using(var command=Command("SELECT sql FROM sqlite_schema WHERE type='table' AND name='StartCancellation'",tx))
            sql=command.ExecuteScalar() as string ?? throw InvalidStartCancellationSchema();
        var shape=string.Concat(sql.Where(character=>!char.IsWhiteSpace(character))).TrimEnd(';').ToUpperInvariant()
            .Replace("CREATETABLEIFNOTEXISTS","CREATETABLE",StringComparison.Ordinal);
        if(shape!="CREATETABLESTARTCANCELLATION(COMMANDIDTEXTNOTNULLPRIMARYKEY)STRICT")
            throw InvalidStartCancellationSchema();
        using(var command=Command("PRAGMA main.table_list('StartCancellation')",tx))
        using(var reader=command.ExecuteReader())
            if(!reader.Read() || reader.GetString(0)!="main" || reader.GetString(1)!="StartCancellation" ||
                reader.GetString(2)!="table" || reader.GetInt64(3)!=1 || reader.GetInt64(4)!=0 || reader.GetInt64(5)!=1 || reader.Read())
                throw InvalidStartCancellationSchema();
        using(var command=Command("PRAGMA main.table_xinfo('StartCancellation')",tx))
        using(var reader=command.ExecuteReader())
            if(!reader.Read() || reader.GetInt64(0)!=0 || reader.GetString(1)!="CommandId" || reader.GetString(2)!="TEXT" ||
                reader.GetInt64(3)!=1 || !reader.IsDBNull(4) || reader.GetInt64(5)!=1 || reader.GetInt64(6)!=0 || reader.Read())
                throw InvalidStartCancellationSchema();
        string index;
        using(var command=Command("PRAGMA main.index_list('StartCancellation')",tx))
        using(var reader=command.ExecuteReader())
        {
            if(!reader.Read() || reader.GetInt64(2)!=1 || reader.GetString(3)!="pk" || reader.GetInt64(4)!=0)
                throw InvalidStartCancellationSchema();
            index=reader.GetString(1);
            if(reader.Read()) throw InvalidStartCancellationSchema();
        }
        using(var command=Command("""
            SELECT cid,name,"desc",coll FROM pragma_index_xinfo($index) WHERE "key"=1
            """,tx,("$index",index)))
        using(var reader=command.ExecuteReader())
            if(!reader.Read() || reader.GetInt64(0)!=0 || reader.GetString(1)!="CommandId" || reader.GetInt64(2)!=0 ||
                reader.GetString(3)!="BINARY" || reader.Read()) throw InvalidStartCancellationSchema();
        if(Convert.ToInt64(Scalar("SELECT count(*) FROM pragma_foreign_key_list('StartCancellation')",tx))!=0 ||
            Convert.ToInt64(Scalar("SELECT count(*) FROM sqlite_schema WHERE type='trigger' AND tbl_name='StartCancellation'",tx))!=0)
            throw InvalidStartCancellationSchema();
    }

    private static InvalidDataException InvalidStartCancellationSchema()=>new("扫描准备记录格式无效，原数据已保留。");
}
