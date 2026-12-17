using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Search.Application;
using Search.Contracts;

namespace Search.Infrastructure.Persistence;

public sealed partial class SqliteResultStore
{
    private const string RecheckIndex = "CREATE UNIQUE INDEX IF NOT EXISTS ix_check_recheck ON CheckRecord(JobId,ItemId,RecheckedFromSeq) WHERE RecheckedFromSeq IS NOT NULL;";

    private void UpgradeDeferredSchema(SqliteTransaction tx)
    {
        EnsureDeferredSchema(tx);
        Execute("PRAGMA user_version=14;",tx);
    }

    private void EnsureDeferredSchema(SqliteTransaction tx)
    {
        foreach(var (name,type,definition) in new[]
        {
            ("DeferredTextJson","TEXT","TEXT"),("RecheckJson","TEXT","TEXT"),
            ("RecheckedFromSeq","INTEGER","INTEGER REFERENCES CheckRecord(Seq)")
        })
        {
            using var command=Command("SELECT type,\"notnull\",dflt_value,pk FROM pragma_table_info('CheckRecord') WHERE name=$name",tx,("$name",name));
            bool exists;
            using(var reader=command.ExecuteReader())
            {
                exists=reader.Read();
                if(exists && (reader.GetString(0)!=type ||reader.GetInt64(1)!=0 ||!reader.IsDBNull(2) ||reader.GetInt64(3)!=0 ||reader.Read()))
                    throw new InvalidDataException("按需检查的数据库字段无效，原数据已保留。");
            }
            if(!exists)Execute("ALTER TABLE CheckRecord ADD COLUMN "+name+" "+definition+";",tx);
        }
        Execute(RecheckIndex,tx);
        // Deferred is an ordinary known decision; the covering predicate must match all count paths.
        Execute("DROP INDEX ix_check_path;",tx);
        Execute(CoveringPathIndex,tx);
        ValidateDeferredSchema(tx);
    }

    private void ValidateDeferredSchema(SqliteTransaction? tx=null)
    {
        foreach(var (name,type) in new[] {("DeferredTextJson","TEXT"),("RecheckJson","TEXT"),("RecheckedFromSeq","INTEGER")})
        {
            using var command=Command("SELECT type,\"notnull\",dflt_value,pk FROM pragma_table_info('CheckRecord') WHERE name=$name",tx,("$name",name));
            using var reader=command.ExecuteReader();
            if(!reader.Read() ||reader.GetString(0)!=type ||reader.GetInt64(1)!=0 ||!reader.IsDBNull(2) ||reader.GetInt64(3)!=0 ||reader.Read())
                throw new InvalidDataException("按需检查的数据库字段无效，原数据已保留。");
        }
        static string Shape(string sql)=>string.Concat(sql.Where(character=>!char.IsWhiteSpace(character))).TrimEnd(';')
            .ToUpperInvariant().Replace("CREATEUNIQUEINDEXIFNOTEXISTS","CREATEUNIQUEINDEX",StringComparison.Ordinal);
        foreach(var (name,expected) in new[] {("ix_check_recheck",RecheckIndex),("ix_check_path",CoveringPathIndex)})
        {
            using var command=Command("SELECT sql FROM sqlite_schema WHERE type='index' AND name=$name",tx,("$name",name));
            if(command.ExecuteScalar() is not string sql ||Shape(sql)!=Shape(expected))
                throw new InvalidDataException("按需检查的数据库索引无效，原数据已保留。");
        }
        if(Convert.ToInt64(Scalar("SELECT count(*) FROM pragma_foreign_key_list('CheckRecord') WHERE \"table\"='CheckRecord' AND \"from\"='RecheckedFromSeq' AND \"to\"='Seq'",tx),CultureInfo.InvariantCulture)!=1)
            throw new InvalidDataException("重新检查的记录关系无效，原数据已保留。");
    }

    public ResultItem? GetRecheck(string jobId,string itemId,long baseSequence) =>
        GetRecheck(jobId,itemId,baseSequence,CancellationToken.None);

    public ResultItem? GetRecheck(string jobId,string itemId,long baseSequence,CancellationToken cancellationToken)
    {
        ValidateId(jobId);ValidateId(itemId);
        if(baseSequence<=0)throw new ArgumentOutOfRangeException(nameof(baseSequence));
        cancellationToken.ThrowIfCancellationRequested();
        queryGate.Wait(cancellationToken);
        try
        {
            Ready();
            // The read connection belongs to this query until the registration is disposed and the gate is released.
            using var registration=cancellationToken.Register(()=>SQLitePCL.raw.sqlite3_interrupt(queryConnection.Handle!));
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var command=QueryCommand($"SELECT {Columns},c.Locations FROM CheckRecord c WHERE c.JobId=$job AND c.ItemId=$item AND c.RecheckedFromSeq=$base",
                    ("$job",jobId),("$item",itemId),("$base",baseSequence));
                ResultItem? item;
                using(var reader=command.ExecuteReader())item=reader.Read()?ReadItem(reader):null;
                cancellationToken.ThrowIfCancellationRequested();
                if(item is null)return null;
                var rows=new List<ResultItem>{item};LoadRuleResults(queryConnection,rows,cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                return rows[0];
            }
            catch(SqliteException error) when(error.SqliteErrorCode==9 &&cancellationToken.IsCancellationRequested)
            {throw new OperationCanceledException("读取检查记录已取消。",error,cancellationToken);}
        }
        finally {queryGate.Release();}
    }

    public CompleteResultResponse CommitRecheck(string jobId,string itemId,long expectedSequence,
        ResultItem item,CancellationToken cancellationToken=default) =>
        CommitRecheckWithFacts(jobId,itemId,expectedSequence,item,cancellationToken).Result;

    public RecheckCommitReceipt CommitRecheckWithFacts(string jobId,string itemId,long expectedSequence,
        ResultItem item,CancellationToken cancellationToken=default)
    {
        ValidateId(jobId);ValidateId(itemId);ArgumentNullException.ThrowIfNull(item);
        if(expectedSequence<=0)throw new ArgumentOutOfRangeException(nameof(expectedSequence));
        if(item.Id!=itemId)throw new ArgumentException("重新检查的项目不一致。");
        _=CommitCore(jobId,[item],expectedSequence,cancellationToken,false,out _,out var receipt,out _);
        return receipt ??throw new IOException("重新检查的保存状态无法确认。");
    }

    public ResultItem? GetRecheckInput(string jobId,string itemId,long sequence,CancellationToken cancellationToken)
    {
        ValidateId(jobId);ValidateId(itemId);
        if(sequence<=0)throw new ArgumentOutOfRangeException(nameof(sequence));
        return QueryRecheckInput(cancellationToken,()=>
        {
            using var command=QueryCommand($"SELECT {Columns},c.Locations FROM CheckRecord c WHERE c.JobId=$job AND c.ItemId=$item AND c.Seq=$seq",
                ("$job",jobId),("$item",itemId),("$seq",sequence));
            ResultItem? item;
            using(var reader=command.ExecuteReader())item=reader.Read()?ReadItem(reader):null;
            cancellationToken.ThrowIfCancellationRequested();
            if(item is null)return null;
            var rows=new List<ResultItem>{item};LoadRuleResults(queryConnection,rows,cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();return rows[0];
        });
    }

    public JobInfo? GetRecheckJob(string jobId,CancellationToken cancellationToken)
    {
        ValidateId(jobId);
        return QueryRecheckInput(cancellationToken,()=>
        {
            using var command=QueryCommand("SELECT * FROM Job WHERE Id=$id",("$id",jobId));
            using var reader=command.ExecuteReader();
            var job=reader.Read()?ReadJob(reader):null;
            cancellationToken.ThrowIfCancellationRequested();return job;
        });
    }

    public JobInfo? GetJob(string jobId,CancellationToken cancellationToken) => GetRecheckJob(jobId,cancellationToken);

    private T QueryRecheckInput<T>(CancellationToken token,Func<T> query)
    {
        token.ThrowIfCancellationRequested();queryGate.Wait(token);
        try
        {
            Ready();
            using var registration=token.Register(()=>SQLitePCL.raw.sqlite3_interrupt(queryConnection.Handle!));
            try {token.ThrowIfCancellationRequested();return query();}
            catch(SqliteException error) when(error.SqliteErrorCode==9 &&token.IsCancellationRequested)
            {throw new OperationCanceledException("读取检查记录已取消。",error,token);}
        }
        finally {queryGate.Release();}
    }

    private RecheckCommitReceipt ReadRecheckReceipt(string jobId,string itemId,long baseSequence,long sequence,
        RecheckOutcome outcome,SqliteTransaction tx,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        ResultItem? item=null;
        if(outcome!=RecheckOutcome.Superseded)
        {
            using var command=Command($"SELECT {Columns},c.Locations FROM CheckRecord c WHERE c.JobId=$job AND c.ItemId=$item AND c.Seq=$seq",tx,
                ("$job",jobId),("$item",itemId),("$seq",sequence));
            using(var reader=command.ExecuteReader())item=reader.Read()?ReadItem(reader):null;
            if(item is null)throw new IOException("重新检查的保存记录无法确认。");
            var rows=new List<ResultItem>{item};LoadRuleResults(connection,rows,token);item=rows[0];
            if(item.Recheck?.FromSequence!=baseSequence)throw new InvalidDataException("重新检查的来源记录不一致。");
        }
        token.ThrowIfCancellationRequested();
        var job=GetJobCore(jobId,tx) ??throw new IOException("扫描记录暂时无法读取。");
        token.ThrowIfCancellationRequested();
        return new(new(baseSequence,outcome,item,outcome==RecheckOutcome.Superseded?"已有新的检查记录，请重新选择；原记录已保留。":null),job);
    }

    private ResultItem ReadRecheckBase(string jobId,string itemId,long expected,SqliteTransaction tx)
    {
        using var command=Command($"SELECT {Columns},c.Locations FROM CheckRecord c WHERE c.JobId=$job AND c.ItemId=$item AND c.Seq=$seq",tx,
            ("$job",jobId),("$item",itemId),("$seq",expected));
        ResultItem? source;
        using(var reader=command.ExecuteReader())source=reader.Read()?ReadItem(reader):null;
        if(source?.DeferredSearch is null)
            throw new ArgumentException("重新检查的来源与原记录不一致。");
        return source;
    }

    private static DeferredTextCheck? ReadDeferred(SqliteDataReader reader,int ordinal)
    {
        if(reader.IsDBNull(ordinal))return null;
        try{return JsonSerializer.Deserialize<DeferredTextCheck>(reader.GetString(ordinal),Protocol.Json)
            ??throw new InvalidDataException("按需检查的读取记录为空。");}
        catch(JsonException error){throw new InvalidDataException("按需检查的读取记录无效，原数据已保留。",error);}
    }

    private static ResultRecheck? ReadRecheck(SqliteDataReader reader,int jsonOrdinal,int baseOrdinal)
    {
        if(reader.IsDBNull(jsonOrdinal) &&reader.IsDBNull(baseOrdinal))return null;
        try
        {
            if(reader.IsDBNull(jsonOrdinal) ||reader.IsDBNull(baseOrdinal))throw new InvalidDataException("重新检查的来源记录不完整。");
            var value=JsonSerializer.Deserialize<ResultRecheck>(reader.GetString(jsonOrdinal),Protocol.Json);
            if(value is null ||value.FromSequence!=reader.GetInt64(baseOrdinal))throw new InvalidDataException("重新检查的来源记录不一致。");
            return value;
        }
        catch(JsonException error){throw new InvalidDataException("重新检查的来源记录无效，原数据已保留。",error);}
    }

    private static void ValidateDeferredRequests(SqliteConnection source,List<ResultItem> rows,CancellationToken token)
    {
        // Legacy rows add no extra lookup. New records must refer to an enabled frozen request and an actual pending base.
        var requests=new Dictionary<string,ScanRequest>(StringComparer.Ordinal);
        foreach(var row in rows.Where(item=>item.DeferredSearch is not null ||item.Recheck is not null))
        {
            token.ThrowIfCancellationRequested();
            if(!requests.TryGetValue(row.JobId,out var request))
            {
                using var command=source.CreateCommand();command.CommandText="SELECT Request FROM Job WHERE Id=$job";
                command.Parameters.AddWithValue("$job",row.JobId);
                try{request=CopyStoredRequest(JsonSerializer.Deserialize<ScanRequest>(command.ExecuteScalar() as string
                    ??throw new InvalidDataException("按需检查所属任务不存在。"),Protocol.Json)!);}
                catch(Exception error) when(error is JsonException or ArgumentException)
                {throw new InvalidDataException("按需检查所属条件无效，原数据已保留。",error);}
                requests.Add(row.JobId,request);
            }
            if(!request.DeferMatchCounts)throw new InvalidDataException("任务没有启用按需检查，原数据已保留。");
            if(row.Recheck is not { } recheck)continue;
            using var parent=source.CreateCommand();
            parent.CommandText="SELECT Path,Coverage,DeferredTextJson FROM CheckRecord WHERE JobId=$job AND ItemId=$item AND Seq=$seq";
            parent.Parameters.AddWithValue("$job",row.JobId);parent.Parameters.AddWithValue("$item",row.Id);parent.Parameters.AddWithValue("$seq",recheck.FromSequence);
            using var reader=parent.ExecuteReader();
            if(!reader.Read() ||reader.GetString(0)!=row.Path ||reader.GetInt32(1)!=(int)ReadCoverage.Deferred ||ReadDeferred(reader,2) is not { } pending)
                throw new InvalidDataException("重新检查的原记录不存在或不一致。");
            try{_ = DeferredTextContract.Copy(pending);}
            catch(ArgumentException error){throw new InvalidDataException("重新检查的原读取记录无效。",error);}
        }
    }
}
