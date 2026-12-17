using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Search.Application;
using Search.Contracts;
using Search.Infrastructure.Files;

namespace Search.Infrastructure.Persistence;

public sealed record SqliteRuntimeInfo(string Version, string SourceId, string JournalMode, int Synchronous);

/// <summary>One writer and one read-only query connection, serialized independently. Run calls off the UI thread.</summary>
public sealed partial class SqliteResultStore : IResultStore, IStartCommandStore, IResultRecheckStore, IResultBatchCommitStore, IFirstPagePreviewStore, IArchiveRecoveryStore, IMailRecoveryStore
{
    private const int ApplicationId = 1179861832;
    private readonly object gate = new();
    private readonly SemaphoreSlim queryGate = new(1,1);
    private readonly SqliteConnection connection;
    private readonly SqliteConnection queryConnection;
    private readonly Dictionary<string,long> totals = [];
    private readonly Queue<string> totalKeys = [];
    private readonly Dictionary<string,string> emptyFilters = [];
    private readonly Queue<string> emptyFilterKeys = [];
    private readonly Dictionary<string,ResultPage> filteredPages = [];
    private PathPreview? pathPreview;
    private sealed record PathPreview(string Key, ResultPage Page, int Counted, string LastPath, string LastId);
    private readonly Queue<(string Key,long Bytes)> pageKeys = [];
    private long cachedPageBytes;
    private readonly Dictionary<(string Job,long Boundary),SnapshotCounts> boundaryCounts=[];
    private readonly Queue<(string Job,long Boundary)> boundaryKeys=[];
    private const int MaximumCursorLength=384*1024;
    private const int PagePayloadBudget=Protocol.MaxFrameBytes-4096;
    private const int SortedPageCandidateLimit=8192;
    // An unselectable derived key keeps directory rows out of extension filters without losing the existing covering index.
    private const string DirectoryExtensionKey="*";
    private bool disposed;
    private Exception? recoveryWriterFailure;
    public SqliteRuntimeInfo RuntimeInfo { get; }

    private const string Columns = """
        c.ItemId,c.JobId,c.Path,c.Size,c.ModifiedTicks,c.MatchState,c.Coverage,
        c.MatchCount,c.CountComplete,c.Reason,c.Provider,c.Seq,c.SourceHash,c.IsDirectory,c.FileHashes,c.MetadataMatches,
        c.DeferredTextJson,c.RecheckJson,c.RecheckedFromSeq,c.ScanLayoutIdentity,c.ArchiveMemberJson,c.MailAttachmentJson,c.CreatedTicks,c.AccessedTicks,c.SelectedContentSourceJson,c.JointContentRejectionJson,c.LinkedSourceJson,c.ReadFailureKind,
        CASE WHEN c.MailAttachmentJson IS NULL THEN 0 ELSE EXISTS(SELECT 1 FROM LegacyMailProjection p WHERE p.Seq=c.Seq AND p.NameSort=c.NameSort COLLATE BINARY AND p.PathSearch=c.PathSearch COLLATE BINARY) END
        """;
    // Retain ordering and all filter/sort metadata in one existing index. Evidence stays in the table.
    private const string CoveringPathIndex = """
        CREATE INDEX ix_check_path ON CheckRecord(JobId,Path,ItemId,Seq,PathSearch,Extension,MatchState,Size,ModifiedTicks,
            (Coverage<>4 AND (MatchState=2 OR Coverage NOT IN(0,5) OR length(trim(coalesce(Reason,'')))>0)),NextSeq);
        """;
    private const string IssueCoverage = "c.Coverage<>4";
    private const string IndexedIssueReasons = "c.MatchState=2 OR c.Coverage NOT IN(0,5) OR length(trim(coalesce(c.Reason,'')))>0";
    private const string NullIssueReason = "instr(coalesce(c.Reason,''),char(0))>0";
    private const string IssueExpression = "(" + IssueCoverage + " AND (" + IndexedIssueReasons + " OR " + NullIssueReason + "))";
    private const string ValidAtBoundary="c.JobId=$job AND c.Seq<=$boundary AND(c.NextSeq IS NULL OR c.NextSeq>$boundary)";
    private const string RuleSchema="""
        CREATE TABLE RuleCheck(
            Seq INTEGER NOT NULL REFERENCES CheckRecord(Seq),RuleId TEXT NOT NULL,
            MatchState INTEGER NOT NULL,MatchCount INTEGER NOT NULL,CountComplete INTEGER NOT NULL,
            PRIMARY KEY(Seq,RuleId)
        ) STRICT;
        CREATE INDEX ix_rule_match ON RuleCheck(RuleId,MatchState,Seq);
        """;

    public SqliteResultStore(string dataDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        string fullDirectory=Path.GetFullPath(dataDirectory);
        if(OperatingSystem.IsWindows() &&
            (fullDirectory.StartsWith(@"\\?\UNC\",StringComparison.OrdinalIgnoreCase) ||
             fullDirectory.StartsWith(@"\\",StringComparison.Ordinal) && !fullDirectory.StartsWith(@"\\?\",StringComparison.Ordinal)))
            throw new ArgumentException("任务库需要保存在本地磁盘，请选择本地数据目录。",nameof(dataDirectory));
        if(OperatingSystem.IsWindows()) fullDirectory=ValidateStorePath(fullDirectory);
        if(OperatingSystem.IsWindows() && new DriveInfo(Path.GetPathRoot(fullDirectory)!).DriveType==DriveType.Network)
            throw new ArgumentException("任务库需要保存在本地磁盘，请选择本地数据目录。",nameof(dataDirectory));
        Directory.CreateDirectory(fullDirectory);
        if(OperatingSystem.IsWindows())
        {
            fullDirectory=ValidateStorePath(fullDirectory);
            foreach(var suffix in new[] { "", "-wal", "-shm", "-journal" })
                ValidateStorePath(Path.Combine(fullDirectory,"results.sqlite"+suffix));
        }
        var options=new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(fullDirectory,"results.sqlite"),
            Pooling = false, Cache = SqliteCacheMode.Private, DefaultTimeout = 2
        };
        connection = new(options.ConnectionString);
        options.Mode=SqliteOpenMode.ReadOnly;
        queryConnection=new(options.ConnectionString);
        try
        {
            connection.Open();
            string version = Convert.ToString(Scalar("SELECT sqlite_version()"),CultureInfo.InvariantCulture)!;
            string source = Convert.ToString(Scalar("SELECT sqlite_source_id()"),CultureInfo.InvariantCulture)!;
            if (!ContainsWalResetFix(version) || string.IsNullOrWhiteSpace(source))
                throw new InvalidOperationException("SQLite组件缺少所需修复，不能安全打开任务库。");
            int appId = Convert.ToInt32(Scalar("PRAGMA application_id"),CultureInfo.InvariantCulture);
            long schemaVersion = Convert.ToInt64(Scalar("PRAGMA user_version"),CultureInfo.InvariantCulture);
            if (appId != 0 && appId != ApplicationId || schemaVersion > 51)
                throw new IncompatibleStoreException();
            if (appId==0 && (schemaVersion!=0 || Convert.ToInt64(Scalar("SELECT count(*) FROM sqlite_master"),CultureInfo.InvariantCulture)!=0))
                throw new UnknownStoreException();
            if (schemaVersion < 0) throw new IncompatibleStoreException();
            // Connection settings do not switch the existing database's persistent journal mode.
            Execute("PRAGMA synchronous=FULL; PRAGMA foreign_keys=ON; PRAGMA trusted_schema=OFF;");
            using (var migration=connection.BeginTransaction(deferred:false))
            {
                // Recheck after acquiring SQLite's writer reservation.
                appId=Convert.ToInt32(Scalar("PRAGMA application_id",migration),CultureInfo.InvariantCulture);
                schemaVersion=Convert.ToInt64(Scalar("PRAGMA user_version",migration),CultureInfo.InvariantCulture);
                if (appId != 0 && appId != ApplicationId || schemaVersion > 51)
                    throw new IncompatibleStoreException();
                if (appId==0 && (schemaVersion!=0 || Convert.ToInt64(Scalar("SELECT count(*) FROM sqlite_master",migration),CultureInfo.InvariantCulture)!=0))
                    throw new UnknownStoreException();
                if (schemaVersion < 0) throw new IncompatibleStoreException();
                if (schemaVersion < 51 && (schemaVersion != 0 || appId != 0 ||
                    Convert.ToInt64(Scalar("SELECT count(*) FROM sqlite_master",migration),CultureInfo.InvariantCulture)!=0))
                    BackupBeforeMigration(fullDirectory,appId,schemaVersion);
                if(schemaVersion==0) CreateSchema(migration);
                else if(schemaVersion<3) UpgradeSchema(migration);
                else if(schemaVersion<4) UpgradeDirectorySchema(migration);
                else if(schemaVersion<5) UpgradeFileHashSchema(migration);
                else if(schemaVersion<6) UpgradeMetadataSchema(migration);
                else if(schemaVersion<13) UpgradeRequestCompatibilitySchema(schemaVersion<11,migration);
                else if(schemaVersion<14) UpgradeDeferredSchema(migration);
                ValidateDeferredSchema(migration);
                ValidateStartCancellationSchema(migration);
                ValidateResultScopeSchema(migration);
                if (schemaVersion < 15) UpgradeScanLayoutSchema(migration);
                ValidateScanLayoutSchema(migration);
                if (schemaVersion < 16) UpgradeTextLayoutSemanticVersion(migration);
                if (schemaVersion < 17) UpgradeAsciiObservationSemanticVersion(migration);
                if (schemaVersion < 18) UpgradeNameSortSchema(migration);
                ValidateNameSortSchema(migration);
                if (schemaVersion < 20) Execute("PRAGMA user_version=20;", migration);
                if (schemaVersion < 21) UpgradeArchiveMemberSchema(migration);
                ValidateArchiveMemberSchema(migration);
                if (schemaVersion < 27) UpgradeMailAttachmentSchema(migration);
                ValidateMailAttachmentSchema(migration);
                if (schemaVersion < 28) UpgradeResultDatesSchema(migration);
                ValidateResultDatesSchema(migration);
                if (schemaVersion < 29) UpgradeResultDateSortSchema(migration);
                ValidateResultDateSortSchema(migration);
                if (schemaVersion < 22) Execute("PRAGMA user_version=22;", migration);
                if (schemaVersion < 23) Execute("PRAGMA user_version=23;", migration);
                if (schemaVersion < 24) UpgradeTypeSortSchema(migration);
                ValidateTypeSortSchema(migration);
                if (schemaVersion < 26) UpgradeCountSortSchema(migration);
                if (schemaVersion < 30) UpgradeUncertainCountSortSchema(migration);
                if (schemaVersion < 27) Execute("PRAGMA user_version=27;", migration);
                if (schemaVersion < 28) Execute("PRAGMA user_version=28;", migration);
                if (schemaVersion < 29) Execute("PRAGMA user_version=29;", migration);
                if (schemaVersion < 30) Execute("PRAGMA user_version=30;", migration);
                if (schemaVersion < 31) UpgradeJobFinishedSchema(migration);
                ValidateJobFinishedSchema(migration);
                if (schemaVersion < 32) UpgradeRuleCountSortSchema(migration);
                ValidateRuleCountSortSchema(migration);
                ValidateLegacyCountScopeSchema(migration);
                if (schemaVersion < 33) UpgradeAnnotationSchema(migration);
                ValidateAnnotationSchema(migration);
                if (schemaVersion < 34) UpgradeAnnotationOrderSchema(migration);
                ValidateAnnotationOrderSchema(migration);
                if (schemaVersion < 35) UpgradeTemplateCountSortSchema(migration);
                ValidateTemplateCountScopeSchema(migration);
                if (schemaVersion < 36) UpgradeSelectedContentSourceSchema(migration);
                ValidateSelectedContentSourceSchema(migration);
                if (schemaVersion < 37) UpgradeJointContentRejectionSchema(migration);
                ValidateJointContentRejectionSchema(migration);
                if (schemaVersion < 43) Execute("PRAGMA user_version=43;", migration);
                if (schemaVersion < 44) UpgradeLinkedSourceSchema(migration);
                ValidateLinkedSourceSchema(migration);
                // Semantic version: older readers must not discard linked request intent.
                if (schemaVersion < 45) Execute("PRAGMA user_version=45;", migration);
                if (schemaVersion < 46) UpgradeReadFailureSchema(migration);
                ValidateReadFailureSchema(migration);
                if (schemaVersion < 47) UpgradeModernTemplateCountSortSchema(migration);
                ValidateModernTemplateCountScopeSchema(migration);
                ValidateCountSortSchema(migration);
                // Older executables cannot read requests with the expanded legacy LIKE budget.
                if (schemaVersion < 48) Execute("PRAGMA user_version=48;", migration);
                // Older executables cannot safely reopen requests with more than 64 locations.
                if (schemaVersion < 49) Execute("PRAGMA user_version=49;", migration);
                // Older executables cannot safely read linked sources scoped to a drive root.
                if (schemaVersion < 50) Execute("PRAGMA user_version=50;", migration);
                if (schemaVersion < 51) UpgradeLegacyMailProjection(migration);
                ValidateLegacyMailProjection(migration);
                // The row reader also needs the compatibility table; reproject
                // schema-21 archive labels only after all reader fields exist.
                if (schemaVersion == 21) UpgradeArchiveLabels(migration);
                Execute("""
                    CREATE TABLE IF NOT EXISTS RuleTextSources(
                        RuleId TEXT PRIMARY KEY, NameText TEXT, BodyText TEXT
                    ) STRICT;
                    """, migration);
                migration.Commit();
            }
            Execute("PRAGMA journal_mode=WAL;");
            string journal=Convert.ToString(Scalar("PRAGMA journal_mode"),CultureInfo.InvariantCulture)!;
            int sync=Convert.ToInt32(Scalar("PRAGMA synchronous"),CultureInfo.InvariantCulture);
            if(journal!="wal" || sync!=2) throw new InvalidOperationException("任务库的可靠保存配置未生效。");
            RuntimeInfo=new(version,source,journal,sync);
            Execute("CREATE INDEX IF NOT EXISTS ix_job_started ON Job(Started DESC,Id);");
            Execute("""
                UPDATE Job SET Status=9, Finished=NULL, Error=COALESCE(Error,'上次任务未正常结束，可继续扫描。')
                WHERE Status IN(0,1,2,3,4);
                """);
            queryConnection.Open();
            queryConnection.CreateFunction<string, string>("result_name_upper", value => value.ToUpperInvariant(), isDeterministic:true);
            queryConnection.CreateFunction<string, long, string>("result_folder", ResultDisplayFolder, isDeterministic:true);
            queryConnection.CreateFunction<string, string?, string, bool>("mail_folder_contains", MailFolderContains, isDeterministic:true);
            queryConnection.CreateFunction<string, string?, string, bool>("archive_folder_contains", ArchiveFolderContains, isDeterministic:true);
            using var queryOptions=queryConnection.CreateCommand();
            queryOptions.CommandText="PRAGMA synchronous=FULL; PRAGMA cache_size=-8192; PRAGMA query_only=ON; PRAGMA trusted_schema=OFF;";
            queryOptions.ExecuteNonQuery();
            if (MarkUnusedResultScopes()) ScheduleScopeCleanup();
        }
        catch { queryConnection.Dispose();connection.Dispose(); throw; }
    }

    private static string ValidateStorePath(string path)
    {
        try { return LocalSourcePathPolicy.Validate(path); }
        catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException or System.Security.SecurityException)
        { throw new StorePathValidationException(error); }
    }

    public static bool ContainsWalResetFix(string version)
    {
        if(!System.Version.TryParse(version,out var v) || v.Major<3) return false;
        return v>=new System.Version(3,51,3)
            || v.Major==3 && v.Minor==50 && v.Build>=7
            || v.Major==3 && v.Minor==44 && v.Build>=6;
    }

    private void CreateSchema(SqliteTransaction tx)
    {
        Execute("""
            CREATE TABLE Job(
                Id TEXT PRIMARY KEY, CommandId TEXT NOT NULL UNIQUE, Request TEXT NOT NULL,
                Started TEXT NOT NULL, Status INTEGER NOT NULL, Discovered INTEGER NOT NULL DEFAULT 0,
                Processed INTEGER NOT NULL DEFAULT 0, Matches INTEGER NOT NULL DEFAULT 0,
                Issues INTEGER NOT NULL DEFAULT 0, Undetermined INTEGER NOT NULL DEFAULT 0,
                LastSequence INTEGER NOT NULL DEFAULT 0, Error TEXT
            ) STRICT;
            CREATE TABLE CheckRecord(
                Seq INTEGER PRIMARY KEY AUTOINCREMENT, JobId TEXT NOT NULL REFERENCES Job(Id),
                ItemId TEXT NOT NULL, Fingerprint TEXT NOT NULL,
                Path TEXT NOT NULL, PathSearch TEXT NOT NULL, Extension TEXT NOT NULL,
                Size INTEGER NOT NULL, ModifiedTicks INTEGER NOT NULL,
                MatchState INTEGER NOT NULL, Coverage INTEGER NOT NULL, MatchCount INTEGER NOT NULL,
                CountComplete INTEGER NOT NULL, Reason TEXT, Provider TEXT, SourceHash TEXT,
                Locations TEXT NOT NULL,NextSeq INTEGER CHECK(NextSeq IS NULL OR NextSeq>Seq),
                IsDirectory INTEGER NOT NULL DEFAULT 0,FileHashes TEXT,MetadataMatches TEXT
            ) STRICT;
            CREATE INDEX ix_check_item ON CheckRecord(JobId,ItemId,Seq DESC);
            CREATE INDEX ix_check_size ON CheckRecord(JobId,Size,ItemId,Seq);
            CREATE INDEX ix_check_modified ON CheckRecord(JobId,ModifiedTicks,ItemId,Seq);
            CREATE INDEX ix_check_sequence ON CheckRecord(JobId,Seq,ItemId);
            CREATE TABLE CurrentResult(
                JobId TEXT NOT NULL REFERENCES Job(Id), ItemId TEXT NOT NULL,
                Seq INTEGER NOT NULL REFERENCES CheckRecord(Seq),
                PRIMARY KEY(JobId,ItemId)
            ) STRICT;
            CREATE TABLE Checkpoint(
                JobId TEXT NOT NULL REFERENCES Job(Id), Seq INTEGER NOT NULL,
                Processed INTEGER NOT NULL, Matches INTEGER NOT NULL, Issues INTEGER NOT NULL,
                Undetermined INTEGER NOT NULL, PRIMARY KEY(JobId,Seq)
            ) STRICT;
            CREATE TABLE RuleSet(Id TEXT PRIMARY KEY, Position INTEGER NOT NULL, Json TEXT NOT NULL) STRICT;
            """,tx);
        Execute(CoveringPathIndex,tx);
        Execute(RuleSchema,tx);
        EnsureStartCancellationSchema(tx);
        EnsureResultScopeSchema(tx);
        EnsureDeferredSchema(tx);
        Execute($"PRAGMA application_id={ApplicationId}; PRAGMA user_version=14;",tx);
    }

    private void UpgradeSchema(SqliteTransaction tx)
    {
        Execute("ALTER TABLE CheckRecord ADD COLUMN NextSeq INTEGER CHECK(NextSeq IS NULL OR NextSeq>Seq);",tx);
        Execute("""
            UPDATE CheckRecord AS c SET NextSeq=(SELECT min(n.Seq) FROM CheckRecord n INDEXED BY ix_check_item
                WHERE n.JobId=c.JobId AND n.ItemId=c.ItemId AND n.Seq>c.Seq)
            WHERE EXISTS(SELECT 1 FROM CheckRecord n INDEXED BY ix_check_item
                WHERE n.JobId=c.JobId AND n.ItemId=c.ItemId AND n.Seq>c.Seq);
            """,tx);
        Execute("DROP INDEX ix_check_path;",tx);
        Execute(CoveringPathIndex,tx);
        Execute(RuleSchema,tx);
        EnsureStartCancellationSchema(tx);
        EnsureResultScopeSchema(tx);
        Execute("ALTER TABLE CheckRecord ADD COLUMN IsDirectory INTEGER NOT NULL DEFAULT 0; ALTER TABLE CheckRecord ADD COLUMN FileHashes TEXT; ALTER TABLE CheckRecord ADD COLUMN MetadataMatches TEXT;",tx);
        EnsureDeferredSchema(tx); Execute("PRAGMA user_version=14;",tx);
    }

    private void UpgradeDirectorySchema(SqliteTransaction tx)
    {
        // Existing facts and fingerprints remain file records; no filesystem lookup or row rewrite is needed.
        EnsureStartCancellationSchema(tx);
        EnsureResultScopeSchema(tx);
        Execute("ALTER TABLE CheckRecord ADD COLUMN IsDirectory INTEGER NOT NULL DEFAULT 0; ALTER TABLE CheckRecord ADD COLUMN FileHashes TEXT; ALTER TABLE CheckRecord ADD COLUMN MetadataMatches TEXT;",tx);
        EnsureDeferredSchema(tx); Execute("PRAGMA user_version=14;",tx);
    }

    private void UpgradeFileHashSchema(SqliteTransaction tx)
    {
        EnsureStartCancellationSchema(tx);
        EnsureResultScopeSchema(tx);
        Execute("ALTER TABLE CheckRecord ADD COLUMN FileHashes TEXT; ALTER TABLE CheckRecord ADD COLUMN MetadataMatches TEXT;",tx);
        EnsureDeferredSchema(tx); Execute("PRAGMA user_version=14;",tx);
    }

    private void UpgradeMetadataSchema(SqliteTransaction tx)
    {
        EnsureStartCancellationSchema(tx);
        EnsureResultScopeSchema(tx);
        Execute("ALTER TABLE CheckRecord ADD COLUMN MetadataMatches TEXT;",tx);
        EnsureDeferredSchema(tx); Execute("PRAGMA user_version=14;",tx);
    }

    private void UpgradeRequestCompatibilitySchema(bool upgradeControls,SqliteTransaction tx)
    {
        if(!upgradeControls) { ValidateStartCancellationSchema(tx); ValidateResultScopeSchema(tx); }
        // Versions11/12 already have controls; deferred observations add their fields in this same migration.
        if(upgradeControls) { EnsureStartCancellationSchema(tx); EnsureResultScopeSchema(tx); }
        EnsureDeferredSchema(tx); Execute("PRAGMA user_version=14;",tx);
    }

    public JobInfo CreateJob(JobInfo job)
    {
        ArgumentNullException.ThrowIfNull(job);
        ArgumentNullException.ThrowIfNull(job.Request);
        if(!Enum.IsDefined(job.Status)) throw new ArgumentException("任务状态不正确。");
        ValidateJobFinished(job);
        ValidateId(job.Id); ValidateId(job.CommandId);
        lock(gate)
        {
            ReadyWrite();
            using var tx=connection.BeginTransaction(deferred:false);
            using(var existing=Command("SELECT * FROM Job WHERE CommandId=$command",tx,("$command",job.CommandId)))
            using(var reader=existing.ExecuteReader())
                if(reader.Read()) { var prior=ReadJob(reader); reader.Close(); tx.Commit(); return prior; }
            if(StartWasCancelled(job.CommandId,tx)) throw new StartCommandCanceledException(job.CommandId);
            var scope=job.Request.ResultScope is null?null:ResultScopeContract.CopyReference(job.Request.ResultScope);
            if(scope is not null)
            {
                if(job.Request.Roots is null || job.Request.Roots.Length!=0) throw InvalidScope();
                var state=ReadScope(scope.Id,tx)!;
                ValidateSealedScope(state); ValidateSourceJob(state.Definition,tx);
                if(state.Reference!=scope) throw ScopeUnavailable();
            }
            string request=JsonSerializer.Serialize(CopyStoredRequest(job.Request),Protocol.Json);
            if(request.Length>Protocol.MaxFrameBytes) throw new ArgumentException("扫描条件过大。",nameof(job));
            Execute("""
                INSERT INTO Job(Id,CommandId,Request,Started,Status,Discovered,Error,ResultScopeId,Finished)
                VALUES($id,$command,$request,$started,$status,$discovered,$error,$scope,$finished)
                """,tx,("$id",job.Id),("$command",job.CommandId),("$request",request),
                ("$started",job.Started.ToUniversalTime().ToString("O",CultureInfo.InvariantCulture)),("$status",(int)job.Status),
                ("$discovered",Math.Max(0,job.Discovered)),("$error",job.Error),("$scope",scope?.Id),
                ("$finished",job.Finished?.ToUniversalTime().ToString("O",CultureInfo.InvariantCulture)));
            var persisted=GetJobCore(job.Id,tx)!;
            tx.Commit();
            return persisted;
        }
    }

    public void UpdateJob(JobInfo job)
    {
        ArgumentNullException.ThrowIfNull(job);
        if(!Enum.IsDefined(job.Status)) throw new ArgumentException("任务状态不正确。");
        ValidateJobFinished(job);
        lock(gate)
        {
            ReadyWrite();
            int changed=Execute("""
                UPDATE Job SET Status=$status,Discovered=MAX(Discovered,$discovered),Error=$error,Finished=$finished WHERE Id=$id
                """,null,("$status",(int)job.Status),("$discovered",Math.Max(0,job.Discovered)),
                ("$error",job.Error),("$finished",job.Finished?.ToUniversalTime().ToString("O",CultureInfo.InvariantCulture)),("$id",job.Id));
            if(changed==0) throw new KeyNotFoundException("任务不存在。");
        }
    }

    public void MarkInterruptedJobsForRecovery()
    {
        lock (gate)
        {
            ReadyWrite();
            Execute("UPDATE Job SET Status=$recovery,Finished=NULL,Error=$error WHERE Status IN ($queued,$running,$pausing,$paused,$stopping)", null,
                ("$recovery", (int)JobStatus.RecoveryNeeded), ("$error", "上次任务未结束，可继续检查。"),
                ("$queued", (int)JobStatus.Queued), ("$running", (int)JobStatus.Running),
                ("$pausing", (int)JobStatus.Pausing), ("$paused", (int)JobStatus.Paused), ("$stopping", (int)JobStatus.Stopping));
        }
    }

    public JobInfo? GetJob(string jobId)
    {
        queryGate.Wait();
        try
        {
            Ready();
            using var cmd=QueryCommand("SELECT * FROM Job WHERE Id=$id",("$id",jobId));
            using var reader=cmd.ExecuteReader();
            return reader.Read()?ReadJob(reader):null;
        }
        finally { queryGate.Release(); }
    }
    public JobInfo? GetJobByCommandId(string commandId) => GetJobByCommandId(commandId,CancellationToken.None);

    public JobInfo? GetJobByCommandId(string commandId,CancellationToken cancellationToken)
    {
        ValidateId(commandId);
        return QueryRecheckInput(cancellationToken,()=>
        {
            using var cmd=QueryCommand("SELECT * FROM Job WHERE CommandId=$command",("$command",commandId));
            using var reader=cmd.ExecuteReader();
            var result=reader.Read()?ReadJob(reader):null;
            cancellationToken.ThrowIfCancellationRequested();return result;
        });
    }
    private JobInfo? GetJobCore(string id,SqliteTransaction? tx=null)
    {
        using var cmd=Command("SELECT * FROM Job WHERE Id=$id",tx,("$id",id));
        using var reader=cmd.ExecuteReader();
        return reader.Read()?ReadJob(reader):null;
    }
    public JobInfo[] RecentJobs()
    {
        queryGate.Wait();
        try
        {
            Ready(); using var cmd=QueryCommand("SELECT * FROM Job ORDER BY Started DESC,Id LIMIT 100");
            using var reader=cmd.ExecuteReader(); var jobs=new List<JobInfo>();
            while(reader.Read()) jobs.Add(ReadJob(reader)); return jobs.ToArray();
        }
        finally { queryGate.Release(); }
    }
    private static JobInfo ReadJob(SqliteDataReader r)
    {
        var request=CopyStoredRequest(JsonSerializer.Deserialize<ScanRequest>(r.GetString(2),Protocol.Json)!);
        var scopeOrdinal=r.GetOrdinal("ResultScopeId");
        var finishedOrdinal=r.GetOrdinal("Finished");
        string? scopeId=r.IsDBNull(scopeOrdinal)?null:r.GetString(scopeOrdinal);
        if(scopeId!=request.ResultScope?.Id) throw ScopeUnavailable();
        return new()
        {
        Id=r.GetString(0),CommandId=r.GetString(1),
        Request=request,
        Started=DateTimeOffset.Parse(r.GetString(3),CultureInfo.InvariantCulture),
        Finished=r.IsDBNull(finishedOrdinal)?null:DateTimeOffset.Parse(r.GetString(finishedOrdinal),CultureInfo.InvariantCulture),Status=(JobStatus)r.GetInt32(4),
        Discovered=r.GetInt64(5),Processed=r.GetInt64(6),Matches=r.GetInt64(7),Issues=r.GetInt64(8),Undetermined=r.GetInt64(9),
        LastSequence=r.GetInt64(10),Error=r.IsDBNull(11)?null:r.GetString(11)
        };
    }

    public long Commit(string jobId,IReadOnlyList<ResultItem> items) =>
        CommitCore(jobId,items,null,CancellationToken.None,false,out _,out _,out _);

    public BatchCommitReceipt CommitWithFacts(string jobId,IReadOnlyList<ResultItem> items)
    {
        _=CommitCore(jobId,items,null,CancellationToken.None,true,out _,out _,out var receipt);
        return receipt ??throw new IOException("任务保存后的状态无法确认。");
    }

    private long CommitCore(string jobId,IReadOnlyList<ResultItem> items,long? recheckBase,
        CancellationToken token,bool captureBatch,out RecheckOutcome outcome,out RecheckCommitReceipt? receipt,out BatchCommitReceipt? batchReceipt)
    {
        outcome=RecheckOutcome.Committed;
        receipt=null;
        batchReceipt=null;
        ArgumentNullException.ThrowIfNull(items);
        if(items.Count>1000) throw new ArgumentException("一次提交最多1000项。",nameof(items));
        lock(gate)
        {
            ReadyWrite();
            token.ThrowIfCancellationRequested();
            using var tx=connection.BeginTransaction();
            var job=GetJobCore(jobId,tx) ?? throw new KeyNotFoundException("任务不存在。");
            var allowedRules=job.Request.SelectedRules.Select(r=>r.Id).ToHashSet(StringComparer.Ordinal);
            if(job.Request.Content is not null)allowedRules.Add("");
            long processed=job.Processed,matches=job.Matches,issues=job.Issues,last=job.LastSequence;
            long unknown=Convert.ToInt64(Scalar("SELECT Undetermined FROM Job WHERE Id=$id",tx,("$id",jobId)),CultureInfo.InvariantCulture);
            try
            {
                if(recheckBase is { } expected)
                {
                    if(!job.Request.DeferMatchCounts)throw new InvalidDataException("任务没有启用按需检查，原数据已保留。");
                    var original=items[0];
                    using var priorQuery=Command("SELECT Seq FROM CheckRecord WHERE JobId=$job AND ItemId=$item AND RecheckedFromSeq=$base",tx,
                        ("$job",jobId),("$item",original.Id),("$base",expected));
                    var prior=priorQuery.ExecuteScalar();
                    if(prior is not null &&prior is not DBNull)
                    {
                        outcome=RecheckOutcome.AlreadyCommitted;
                        var savedSequence=Convert.ToInt64(prior,CultureInfo.InvariantCulture);
                        var saved=ReadRecheckReceipt(jobId,original.Id,expected,savedSequence,outcome,tx,token);
                        token.ThrowIfCancellationRequested();tx.Commit();receipt=saved;return savedSequence;
                    }
                    var source=ReadRecheckBase(jobId,original.Id,expected,tx);
                    using var currentQuery=Command("SELECT Seq FROM CurrentResult WHERE JobId=$job AND ItemId=$item",tx,
                        ("$job",jobId),("$item",original.Id));
                    var current=currentQuery.ExecuteScalar();
                    if(current is null ||current is DBNull ||Convert.ToInt64(current,CultureInfo.InvariantCulture)!=expected)
                    {
                        outcome=RecheckOutcome.Superseded;
                        var superseded=ReadRecheckReceipt(jobId,original.Id,expected,0,outcome,tx,token);
                        token.ThrowIfCancellationRequested();tx.Commit();receipt=superseded;return 0;
                    }
                    if(original.Path!=source.Path ||original.IsDirectory ||original.DeferredSearch is not null ||original.Recheck?.FromSequence!=expected)
                        throw new ArgumentException("重新检查的来源与原记录不一致。");
                }
                foreach(var original in items)
                {
                    token.ThrowIfCancellationRequested();
                    ArgumentNullException.ThrowIfNull(original);
                    DeferredTextContract.ValidateResult(original);
                    if(original.Recheck is not null && recheckBase is null ||
                        original.DeferredSearch is not null && !job.Request.DeferMatchCounts)
                        throw new ArgumentException("此结果不属于任务的按需检查方式。");
                    ValidateId(original.Id);
                    if(original.JobId is null || original.JobId.Length!=0 && original.JobId!=jobId) throw new ArgumentException("结果不属于当前任务。");
                    if(string.IsNullOrWhiteSpace(original.Path) || original.Path.Length>32768 || original.Size<0
                        ||original.MatchCount<0 || !Enum.IsDefined(original.Match) || !Enum.IsDefined(original.Coverage)
                        ||!ContentReadFailureContract.IsValid(original)
                        ||original.Locations is null || original.Locations.Length>10000
                        ||original.Locations.Any(l=>l is null || l.Offset<0 || l.Length<0 || l.Word is null
                            ||l.RuleIds is null || l.RuleIds.Length>64 || l.RuleIds.Any(id=>id is null ||id.Length>256
                                ||id.Length!=0 &&string.IsNullOrWhiteSpace(id)||!allowedRules.Contains(id)))
                        ||original.RuleResults is null || original.RuleResults.Length>64
                        ||original.RuleResults.Any(r=>r is null || r.RuleId is null ||r.RuleId.Length>256
                            ||r.RuleId.Length!=0 &&string.IsNullOrWhiteSpace(r.RuleId)||!allowedRules.Contains(r.RuleId)
                            ||!Enum.IsDefined(r.Match)||r.MatchCount<0)
                        ||original.RuleResults.Select(r=>r.RuleId).Distinct(StringComparer.Ordinal).Count()!=original.RuleResults.Length)
                        throw new ArgumentException("结果内容不正确。");
                    if(original.Coverage==ReadCoverage.Excluded && original.Match!=MatchStatus.NotMatched)
                        throw new ArgumentException("已排除的项目不能标记为匹配或待确定。");
                    if (original.LegacyMailName && (original.MailAttachment is null || original.Sequence <= 0 ||
                        Convert.ToInt64(Scalar("""
                            SELECT EXISTS(SELECT 1 FROM LegacyMailProjection p JOIN CheckRecord c ON c.Seq=p.Seq JOIN CurrentResult v ON v.Seq=c.Seq
                                WHERE p.Seq=$seq AND c.JobId=$job AND c.ItemId=$item
                                  AND p.NameSort=c.NameSort COLLATE BINARY AND p.PathSearch=c.PathSearch COLLATE BINARY)
                            """, tx, ("$seq", original.Sequence), ("$job", jobId), ("$item", original.Id)), CultureInfo.InvariantCulture) != 1))
                        throw new ArgumentException("旧邮件名称身份无法确认，原记录已保留。");
                    var nameRuleIds=original.IsDirectory?job.Request.SelectedRules.Where(rule=>rule.NameOnly).Select(rule=>rule.Id).ToHashSet(StringComparer.Ordinal):null;
                    var nameDirectoryRules=!job.Request.RequireContentAndAnyRule && original.IsDirectory && original.Provider==RuleSet.NameOnlyProvider &&
                        job.Request.Target!=SearchTarget.Files && nameRuleIds!.Count>0 && job.Request.MinimumBytes is null &&
                        job.Request.MaximumBytes is null && job.Request.Extensions.Length==0 &&
                        (job.Request.Content is null && job.Request.SelectedRules.All(rule=>rule.NameOnly) || job.Request.RuleRelation==RuleRelation.Any) &&
                        original.RuleResults.Length==allowedRules.Count &&
                        original.RuleResults.Select(rule=>rule.RuleId).ToHashSet(StringComparer.Ordinal).SetEquals(allowedRules) &&
                        original.RuleResults.All(rule=>nameRuleIds!.Contains(rule.RuleId) || rule.Match==MatchStatus.NotMatched);
                    if(original.IsDirectory && (original.Size!=0 || original.MatchCount!=0 || original.Locations.Length!=0 || original.SourceHash is not null ||
                        original.FileHashes is not null ||
                        original.RuleResults.Any(rule=>rule.MatchCount!=0 || !Enum.IsDefined(rule.Match) ||
                            !nameDirectoryRules && (rule.Match==MatchStatus.Matched || rule.CountComplete)) ||
                        original.Match==MatchStatus.Matched && (original.Coverage!=ReadCoverage.Complete ||
                            !string.IsNullOrWhiteSpace(original.Reason) || original.RuleResults.Length!=0 && !nameDirectoryRules)))
                        throw new ArgumentException("文件夹结果不能包含正文、文件大小或正文命中结论。");
                    if (original.ScanLayoutIdentity is { } layout &&
                        (layout.Length!=67 || !(layout.StartsWith("v1:",StringComparison.Ordinal) ||
                            layout.StartsWith("v2:",StringComparison.Ordinal) && original.Provider=="document:segments-v1") ||
                         layout.Skip(3).Any(ch=>!Uri.IsHexDigit(ch)) ||
                         !(original.Provider=="document:segments-v1" && original.Coverage is (ReadCoverage.Complete or ReadCoverage.Partial) ||
                           original.Provider=="text" && original.Coverage is (ReadCoverage.Complete or ReadCoverage.Partial)) || original.SourceHash is not { Length:64 } ||
                         original.SourceHash.Any(ch=>!Uri.IsHexDigit(ch)) || original.IsDirectory))
                        throw new ArgumentException("扫描布局身份无效。");
                    SelectedContentSourceContract.Validate(original);
                    if (original.JointContentRejection is { } proof) new JointContentRejectionProof(job.Request).ValidateFor(proof, original);
                    if (original.SelectedContentSource is not null) ResultContentReadOptions.ValidateSelection(job.Request, original);
                    var archiveMember=CopyArchiveMember(original);
                    var mailAttachment=original.MailAttachment is null ? null : MailAttachmentContract.CopyResult(original);
                    var fileHashes=ValidateFileHashResult(original);
                    var metadataMatches=CopyMetadataMatches(original,job.Request);
                    var item=original with{JointContentRejection=JointContentRejectionCodec.Copy(original.JointContentRejection),JobId=jobId,Sequence=0,Modified=original.Modified.ToUniversalTime(),
                        CreatedUtc=original.CreatedUtc?.ToUniversalTime(),AccessedUtc=original.AccessedUtc?.ToUniversalTime(),
                        Reason=NormalizeReason(original.Reason),
                        ScanLayoutIdentity=original.ScanLayoutIdentity?.ToUpperInvariant().Replace("V1:","v1:",StringComparison.Ordinal).Replace("V2:","v2:",StringComparison.Ordinal),
                        ArchiveMember=archiveMember,MailAttachment=mailAttachment,FileHashes=fileHashes,MetadataMatches=metadataMatches,SourceHash=fileHashes is null?original.SourceHash:original.SourceHash!.ToUpperInvariant(),
                        RuleResults=original.RuleResults.OrderBy(r=>r.RuleId,StringComparer.Ordinal).ToArray(),
                        Locations=original.Locations.Select(l=>l with{RuleIds=l.RuleIds.ToArray()}).ToArray()};
                    byte[] payload=JsonSerializer.SerializeToUtf8Bytes(item,Protocol.Json);
                    if(payload.Length>Protocol.MaxFrameBytes) throw new ArgumentException("单项结果过大。");
                    if(payload.Length>PagePayloadBudget-MaximumCursorLength-1024) EnsureListItemFits(item);
                    string hash=Convert.ToHexString(SHA256.HashData(payload));
                    string? previousHash=null;
                    long? previousSequence=null;
                    MatchStatus oldMatch=MatchStatus.NotMatched;
                    ReadCoverage oldCoverage=ReadCoverage.Complete; string? oldReason=null;
                    using(var previous=Command("""
                        SELECT c.Fingerprint,c.MatchState,c.Coverage,c.Reason,c.Seq FROM CurrentResult v
                        JOIN CheckRecord c ON c.Seq=v.Seq WHERE v.JobId=$job AND v.ItemId=$item
                        """,tx,("$job",jobId),("$item",item.Id)))
                    using(var r=previous.ExecuteReader())
                    {
                        if(r.Read())
                        {
                            previousHash=r.GetString(0);oldMatch=(MatchStatus)r.GetInt32(1);
                            oldCoverage=(ReadCoverage)r.GetInt32(2);oldReason=r.IsDBNull(3)?null:r.GetString(3);
                            previousSequence=r.GetInt64(4);
                        }
                    }
                    if(previousHash==hash || archiveMember is not null && previousHash is not null &&
                        previousHash==LegacyArchiveFingerprint(payload,item)) continue;
                    if(previousHash is null) processed++;
                    matches+=(item.Match==MatchStatus.Matched?1:0)-(oldMatch==MatchStatus.Matched?1:0);
                    unknown+=(item.Match==MatchStatus.Undetermined?1:0)-(oldMatch==MatchStatus.Undetermined?1:0);
                    issues+=(IsIssue(item.Match,item.Coverage,item.Reason)?1:0)-(IsIssue(oldMatch,oldCoverage,oldReason)?1:0);
                    Execute("""
                        INSERT INTO CheckRecord(JobId,ItemId,Fingerprint,Path,PathSearch,Extension,NameSort,Size,
                            ModifiedTicks,MatchState,Coverage,MatchCount,CountComplete,Reason,Provider,SourceHash,Locations,IsDirectory,FileHashes,MetadataMatches,
                            DeferredTextJson,RecheckJson,RecheckedFromSeq,ScanLayoutIdentity,ArchiveMemberJson,MailAttachmentJson,CreatedTicks,AccessedTicks,RuleCountsComplete,SelectedContentSourceJson,JointContentRejectionJson,LinkedSourceJson,ReadFailureKind)
                        VALUES($job,$item,$hash,$path,$search,$extension,$name,$size,$modified,$match,$coverage,
                            $count,$complete,$reason,$provider,$source,$locations,$directory,$fileHashes,$metadataMatches,
                            $deferred,$recheck,$recheckedFrom,$scanLayout,$archiveMember,$mailAttachment,$created,$accessed,$ruleCountsComplete,$selectedContentSource,$jointContentRejection,$linkedSource,$readFailureKind)
                        """,tx,("$job",jobId),("$item",item.Id),("$hash",hash),("$path",item.Path),
                        ("$search",item.DisplayPath.ToUpperInvariant()),("$extension",item.IsDirectory?DirectoryExtensionKey:item.Extension),("$name",item.Name),("$size",item.Size),
                        ("$modified",item.Modified.UtcTicks),("$match",(int)item.Match),("$coverage",(int)item.Coverage),
                        ("$count",item.MatchCount),("$complete",item.CountComplete?1:0),("$reason",item.Reason),
                        ("$provider",item.Provider),("$source",item.SourceHash),
                        ("$locations",JsonSerializer.Serialize(item.Locations,Protocol.Json)),("$directory",item.IsDirectory?1:0),
                        ("$fileHashes",item.FileHashes is null?null:JsonSerializer.Serialize(item.FileHashes,Protocol.Json)),
                        ("$metadataMatches",item.MetadataMatches is null?null:JsonSerializer.Serialize(item.MetadataMatches,Protocol.Json)),
                        ("$deferred",item.DeferredSearch is null?null:JsonSerializer.Serialize(item.DeferredSearch,Protocol.Json)),
                        ("$recheck",item.Recheck is null?null:JsonSerializer.Serialize(item.Recheck,Protocol.Json)),
                        ("$recheckedFrom",item.Recheck?.FromSequence),("$scanLayout",item.ScanLayoutIdentity),
                        ("$archiveMember",item.ArchiveMember is null?null:JsonSerializer.Serialize(item.ArchiveMember,Protocol.Json)),
                        ("$mailAttachment",item.MailAttachment is null?null:JsonSerializer.Serialize(item.MailAttachment,Protocol.Json)),
                        ("$created",item.CreatedUtc?.UtcTicks),("$accessed",item.AccessedUtc?.UtcTicks),
                        ("$ruleCountsComplete",item.RuleResults.All(rule=>rule.CountComplete)?1:0),
                        ("$selectedContentSource",item.SelectedContentSource is null?null:SelectedContentSourceCodec.Write(item.SelectedContentSource)),
                        ("$jointContentRejection",item.JointContentRejection is null?null:JointContentRejectionCodec.Write(item.JointContentRejection)),
                        ("$linkedSource",item.LinkedSource is null?null:LinkedFileSourceCodec.Write(item.LinkedSource)),
                        ("$readFailureKind",item.FailureKind is { } failureKind ? (int)failureKind : null));
                    last=Convert.ToInt64(Scalar("SELECT last_insert_rowid()",tx),CultureInfo.InvariantCulture);
                    if (item.LegacyMailName)
                        Execute("INSERT INTO LegacyMailProjection(Seq,NameSort,PathSearch,MetadataMatches) VALUES($seq,$name,$path,$metadata)", tx,
                            ("$seq", last), ("$name", item.Name), ("$path", item.DisplayPath.ToUpperInvariant()),
                            ("$metadata", item.MetadataMatches is null ? null : JsonSerializer.Serialize(item.MetadataMatches, Protocol.Json)));
                    if(previousSequence is not null)
                        Execute("UPDATE CheckRecord SET NextSeq=$next WHERE Seq=$old",tx,("$next",last),("$old",previousSequence));
                    foreach(var rule in item.RuleResults)
                        Execute("INSERT INTO RuleCheck VALUES($seq,$rule,$match,$count,$complete)",tx,
                            ("$seq",last),("$rule",rule.RuleId),("$match",(int)rule.Match),("$count",rule.MatchCount),("$complete",rule.CountComplete?1:0));
                    Execute("""
                        INSERT INTO CurrentResult(JobId,ItemId,Seq) VALUES($job,$item,$seq)
                        ON CONFLICT(JobId,ItemId) DO UPDATE SET Seq=excluded.Seq
                        """,tx,("$job",jobId),("$item",item.Id),("$seq",last));
                }
                if(last!=job.LastSequence)
                {
                    Execute("""
                        UPDATE Job SET Processed=$processed,Matches=$matches,Issues=$issues,
                            Undetermined=$unknown,LastSequence=$seq,
                            Status=CASE WHEN $recheck=1 AND Status IN($completed,$withIssues)
                                THEN CASE WHEN $issues=0 THEN $completed ELSE $withIssues END ELSE Status END WHERE Id=$job;
                        INSERT INTO Checkpoint VALUES($job,$seq,$processed,$matches,$issues,$unknown);
                        """,tx,("$processed",processed),("$matches",matches),("$issues",issues),
                        ("$unknown",unknown),("$seq",last),("$job",jobId),("$recheck",recheckBase is null?0:1),
                        ("$completed",(int)JobStatus.Completed),("$withIssues",(int)JobStatus.CompletedWithIssues));
                }
                var committed=recheckBase is { } baseSequence
                    ?ReadRecheckReceipt(jobId,items[0].Id,baseSequence,last,outcome,tx,token):null;
                BatchCommitReceipt? batch=null;
                if(captureBatch)
                {
                    var saved=GetJobCore(jobId,tx) ??throw new IOException("任务保存后的状态无法确认。");
                    if(saved.Id!=job.Id ||saved.CommandId!=job.CommandId ||!Enum.IsDefined(saved.Status) ||
                        last<0 ||last<job.LastSequence ||saved.LastSequence!=last ||saved.Discovered<0 ||
                        saved.Processed<0 ||saved.Processed<job.Processed ||saved.Matches<0 ||saved.Matches>saved.Processed ||
                        saved.Issues<0 ||saved.Issues>saved.Processed ||saved.Undetermined<0 ||saved.Undetermined>saved.Processed)
                        throw new IOException("任务保存后的计数无法确认。");
                    batch=new(last,saved);
                }
                token.ThrowIfCancellationRequested(); tx.Commit(); receipt=committed; batchReceipt=batch; return last;
            }
            catch(Exception error)
            {
                Exception? cleanup=null;
                try {tx.Rollback();}
                catch(Exception rollback){cleanup=rollback;error.Data["Commit.Rollback"]=rollback;}
                try {tx.Dispose();}
                catch(Exception disposal){cleanup??=disposal;error.Data["Commit.TransactionDispose"]=disposal;}
                bool unsafeWriter;
                try {unsafeWriter=tx.Connection is not null ||SQLitePCL.raw.sqlite3_get_autocommit(connection.Handle!)==0;}
                catch(Exception state){unsafeWriter=true;cleanup??=state;error.Data["Commit.TransactionState"]=state;}
                if(cleanup is not null ||unsafeWriter)
                {
                    var failure=new IOException("结果写入未能可靠回退，原记录仍可查看。",error);
                    if(unsafeWriter)recoveryWriterFailure??=failure;
                    throw failure;
                }
                throw;
            }
        }
    }

    public void PrepareRecovery(string jobId,CancellationToken cancellationToken=default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock(gate)
        {
            ReadyWrite();
            cancellationToken.ThrowIfCancellationRequested();
            var job=GetJobCore(jobId) ?? throw new KeyNotFoundException("任务不存在。");
            var originalCache=Convert.ToInt64(Scalar("PRAGMA main.cache_size"),CultureInfo.InvariantCulture);
            SqliteTransaction? tx=null;
            Exception? failure=null,cleanupFailure=null,interruptFailure=null;
            bool committed=false,rolledBack=false,cacheTouched=false,progressInstalled=false,beginAttempted=false,cancellationFailure=false,writerUnusable=false;
            var callbackGate=new object();
            int armed=1,cancellationObserved=0;
            CancellationTokenRegistration registration=default;
            SQLitePCL.delegate_progress progress=_=>
            {
                if(Volatile.Read(ref armed)==0 || !cancellationToken.IsCancellationRequested)return 0;
                Volatile.Write(ref cancellationObserved,1);return 1;
            };
            void RetainFailure(Exception error,string phase)
            {
                cleanupFailure??=error;
                if(failure is null) failure=error;
                else failure.Data["PrepareRecovery."+phase]=error;
            }
            void CheckCancellation()
            {
                if(!cancellationToken.IsCancellationRequested)return;
                Volatile.Write(ref cancellationObserved,1);
                throw new OperationCanceledException(cancellationToken);
            }
            try
            {
                if(cancellationToken.CanBeCanceled)
                {
                    SQLitePCL.raw.sqlite3_progress_handler(connection.Handle!,1000,progress,null!);
                    progressInstalled=true;
                    registration=cancellationToken.UnsafeRegister(_=>
                    {
                        lock(callbackGate)
                        {
                            if(armed==0)return;
                            Volatile.Write(ref cancellationObserved,1);
                            try { SQLitePCL.raw.sqlite3_interrupt(connection.Handle!); }
                            catch(Exception error) { Interlocked.CompareExchange(ref interruptFailure,error,null); }
                        }
                    },null);
                }
                CheckCancellation();cacheTouched=true;
                Execute("PRAGMA main.cache_size=-65536");
                if(Convert.ToInt64(Scalar("PRAGMA main.cache_size"),CultureInfo.InvariantCulture)!=-65536)
                    throw new IOException("恢复任务的临时设置未能生效。");
                CheckCancellation();
                if(SQLitePCL.raw.sqlite3_get_autocommit(connection.Handle!)==0)
                {
                    writerUnusable=true;
                    throw new IOException("恢复前仍有未完成的存储操作，任务记录已保留。");
                }
                beginAttempted=true;
                tx=connection.BeginTransaction();
                CheckCancellation();
                // The read side remains immutable; only the current projection moves to the new checks.
                int added=Execute("""
                    INSERT INTO CheckRecord(JobId,ItemId,Fingerprint,Path,PathSearch,Extension,NameSort,Size,
                        ModifiedTicks,MatchState,Coverage,MatchCount,CountComplete,Reason,Provider,SourceHash,Locations,IsDirectory,FileHashes,MetadataMatches,
                        DeferredTextJson,RecheckJson,RecheckedFromSeq,ArchiveMemberJson,MailAttachmentJson,CreatedTicks,AccessedTicks,RuleCountsComplete)
                    SELECT c.JobId,c.ItemId,'RECOVERY:'||lower(hex(randomblob(16))),c.Path,c.PathSearch,
                        c.Extension,c.NameSort,c.Size,c.ModifiedTicks,2,3,0,0,CASE WHEN c.MailAttachmentJson IS NOT NULL THEN '邮件附件尚未复核' WHEN c.ArchiveMemberJson IS NOT NULL THEN '压缩包内文件尚未复核' ELSE '恢复后尚未复核' END,c.Provider,c.SourceHash,'[]',c.IsDirectory,c.FileHashes,c.MetadataMatches,NULL,NULL,NULL,c.ArchiveMemberJson,c.MailAttachmentJson,c.CreatedTicks,c.AccessedTicks,0
                    FROM CurrentResult v JOIN CheckRecord c ON c.Seq=v.Seq
                    WHERE v.JobId=$job AND c.Coverage<>4
                        AND NOT(c.MatchState=2 AND c.Coverage=3 AND (coalesce(c.Reason,'')='恢复后尚未复核'
                            OR c.ArchiveMemberJson IS NOT NULL AND c.Reason='压缩包内文件尚未复核'
                            OR c.MailAttachmentJson IS NOT NULL AND c.Reason='邮件附件尚未复核'))
                    """,tx,("$job",jobId));
                CheckCancellation();
                if(added!=0)
                {
                    // NextSeq is derived validity; the committed check's facts and evidence stay unchanged.
                    Execute("""
                        UPDATE CheckRecord AS c SET NextSeq=(SELECT min(n.Seq) FROM CheckRecord n INDEXED BY ix_check_item
                            WHERE n.JobId=c.JobId AND n.ItemId=c.ItemId AND n.Seq>c.Seq)
                        WHERE c.Seq IN(SELECT Seq FROM CurrentResult WHERE JobId=$job)
                            AND EXISTS(SELECT 1 FROM CheckRecord n INDEXED BY ix_check_item
                                WHERE n.JobId=c.JobId AND n.ItemId=c.ItemId AND n.Seq>c.Seq);
                        INSERT INTO LegacyMailProjection(Seq,NameSort,PathSearch,MetadataMatches)
                        SELECT c.NextSeq,p.NameSort,p.PathSearch,c.MetadataMatches FROM CurrentResult v
                        JOIN CheckRecord c ON c.Seq=v.Seq JOIN LegacyMailProjection p ON p.Seq=c.Seq
                        WHERE v.JobId=$job AND c.NextSeq IS NOT NULL AND p.NameSort=c.NameSort COLLATE BINARY
                            AND p.PathSearch=c.PathSearch COLLATE BINARY;
                        INSERT INTO RuleCheck(Seq,RuleId,MatchState,MatchCount,CountComplete)
                        SELECT c.NextSeq,r.RuleId,2,0,0 FROM CurrentResult v
                        JOIN CheckRecord c ON c.Seq=v.Seq JOIN RuleCheck r ON r.Seq=c.Seq
                        WHERE v.JobId=$job AND c.NextSeq IS NOT NULL;
                        """,tx,("$job",jobId));
                    CheckCancellation();
                    Execute("""
                        UPDATE CurrentResult SET Seq=(SELECT max(n.Seq) FROM CheckRecord n
                            WHERE n.JobId=CurrentResult.JobId AND n.ItemId=CurrentResult.ItemId)
                        WHERE JobId=$job
                        """,tx,("$job",jobId));
                    CheckCancellation();
                    using var cmd=Command("""
                        SELECT count(*),coalesce(sum(c.MatchState=0),0),
                            coalesce(sum(c.Coverage<>4 AND(c.MatchState=2 OR c.Coverage NOT IN(0,5) OR length(trim(coalesce(c.Reason,'')))>0)),0),
                            coalesce(sum(c.MatchState=2),0),coalesce(max(c.Seq),0)
                        FROM CurrentResult v JOIN CheckRecord c ON c.Seq=v.Seq WHERE v.JobId=$job
                        """,tx,("$job",jobId));
                    long processed,matches,issues,unknown,last;
                    using(var r=cmd.ExecuteReader())
                    {
                        r.Read(); processed=r.GetInt64(0);matches=r.GetInt64(1);issues=r.GetInt64(2);
                        unknown=r.GetInt64(3);last=r.GetInt64(4);
                    }
                    CheckCancellation();
                    Execute("""
                        UPDATE Job SET Processed=$processed,Matches=$matches,Issues=$issues,
                            Undetermined=$unknown,LastSequence=$seq WHERE Id=$job;
                        INSERT INTO Checkpoint VALUES($job,$seq,$processed,$matches,$issues,$unknown);
                        """,tx,("$processed",processed),("$matches",matches),("$issues",issues),
                        ("$unknown",unknown),("$seq",last),("$job",jobId));
                }
                CheckCancellation();
                tx.Commit();
                committed=true;
            }
            catch(Exception error)
            {
                failure=error;
                cancellationFailure=cancellationToken.IsCancellationRequested && Volatile.Read(ref cancellationObserved)!=0 &&
                    (error is OperationCanceledException cancelledError && cancelledError.CancellationToken==cancellationToken ||
                     error is SqliteException { SqliteErrorCode:9 });
            }
            finally
            {
                // Disarm and observe this registration before any cleanup SQL or the next writer.
                lock(callbackGate) Volatile.Write(ref armed,0);
                if(progressInstalled)
                    try { SQLitePCL.raw.sqlite3_progress_handler(connection.Handle!,0,null!,null!); }
                    catch(Exception error) { writerUnusable=true;RetainFailure(error,"ProgressUninstall"); }
                try { registration.Dispose(); }
                catch(Exception error) { writerUnusable=true;RetainFailure(error,"CancellationRegistration"); }
                if(interruptFailure is { } callbackError)RetainFailure(callbackError,"InterruptCallback");
                GC.KeepAlive(progress);
                if(!committed && tx is not null)
                    try { tx.Rollback();rolledBack=true; }
                    catch(Exception rollback) { RetainFailure(rollback,"Rollback"); }
                else if(!committed && beginAttempted)
                    try
                    {
                        if(SQLitePCL.raw.sqlite3_get_autocommit(connection.Handle!)==0)
                        { Execute("ROLLBACK");rolledBack=true; }
                    }
                    catch(Exception rollback) { RetainFailure(rollback,"Rollback"); }
                try { tx?.Dispose(); }
                catch(Exception error) { RetainFailure(error,"TransactionDispose"); }
                if(beginAttempted)try
                {
                    if(SQLitePCL.raw.sqlite3_get_autocommit(connection.Handle!)==0 || tx?.Connection is not null)
                        throw new IOException("恢复事务尚未可靠结束，任务记录已保留。");
                }
                catch(Exception error) { writerUnusable=true;RetainFailure(error,"TransactionState"); }
                if(cacheTouched)try
                {
                    Execute("PRAGMA main.cache_size="+originalCache.ToString(CultureInfo.InvariantCulture));
                    if(Convert.ToInt64(Scalar("PRAGMA main.cache_size"),CultureInfo.InvariantCulture)!=originalCache)
                        throw new IOException("恢复任务后未能还原临时设置。");
                }
                catch(Exception error) { RetainFailure(error,"CacheRestore"); }
            }
            if(failure is not null)
            {
                failure.Data["PrepareRecovery.Committed"]=committed;
                failure.Data["PrepareRecovery.RolledBack"]=rolledBack;
                if(cancellationFailure)
                {
                    Exception replacement=cleanupFailure is not null
                        ? new IOException("取消恢复后未能可靠完成清理，任务记录已保留。",cleanupFailure)
                        : failure is OperationCanceledException ? failure
                        : new OperationCanceledException("任务恢复已取消。",failure,cancellationToken);
                    if(!ReferenceEquals(replacement,failure))
                    {
                        foreach(var key in failure.Data.Keys)replacement.Data[key]=failure.Data[key];
                        if(cleanupFailure is not null)replacement.Data["PrepareRecovery.Cancellation"]=failure;
                        failure=replacement;
                    }
                }
                if(writerUnusable)recoveryWriterFailure??=failure;
                ExceptionDispatchInfo.Capture(failure).Throw();
            }
        }
    }


    public ResultPage Query(PageRequest request,CancellationToken cancellationToken=default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        queryGate.Wait(cancellationToken);
        try
        {
            Ready();
            // Registration ends before the gate opens, so interrupt never targets a closed/reused connection.
            using var registration=cancellationToken.Register(()=>SQLitePCL.raw.sqlite3_interrupt(queryConnection.Handle!));
            try { return QueryCore(request,cancellationToken,preview:false); }
            catch(SqliteException error) when(error.SqliteErrorCode==9 && cancellationToken.IsCancellationRequested)
            { throw new OperationCanceledException("查询已取消。",error,cancellationToken); }
        }
        finally { queryGate.Release(); }
    }

    public ResultPagePreview QueryFirstPagePreview(PageRequest request,CancellationToken cancellationToken=default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if(request.Cursor is not null)throw new ArgumentException("首批结果不能使用翻页位置。",nameof(request));
        cancellationToken.ThrowIfCancellationRequested();
        queryGate.Wait(cancellationToken);
        try
        {
            Ready();
            using var registration=cancellationToken.Register(()=>SQLitePCL.raw.sqlite3_interrupt(queryConnection.Handle!));
            try
            {
                var page=QueryCore(request,cancellationToken,preview:true);
                return new(page.Items,page.Boundary,page.NextCursor is not null)
                    { FoundTotal=page.FoundTotal,UndeterminedTotal=page.UndeterminedTotal,AnnotationBoundary=page.AnnotationBoundary };
            }
            catch(SqliteException error) when(error.SqliteErrorCode==9 && cancellationToken.IsCancellationRequested)
            { throw new OperationCanceledException("查询已取消。",error,cancellationToken); }
        }
        finally { queryGate.Release(); }
    }

    private ResultPage QueryCore(PageRequest request,CancellationToken token,bool preview)
    {
        if(string.IsNullOrEmpty(request.Filter) && request.TextFilters is not { Length: > 0 } && request.AnnotationFilter is null && request.IssueGroup is null) return ReadPageCore(request,token,preview);
        // Foreground text filtering and cache preparation otherwise compete for the same data.
        pathProjectionMayBuild.Reset();
        try { return ReadPageCore(request,token,preview); }
        finally { pathProjectionMayBuild.Set(); }
    }

    private ResultPage ReadPageCore(PageRequest request,CancellationToken token,bool preview)
    {
        token.ThrowIfCancellationRequested();
        IssueGroupFilter.Validate(request.IssueGroup, request.View);
        if(request.PageSize<1 || !Enum.IsDefined(request.View)) throw new ArgumentException("结果范围无效。");
        if(new[]{request.Filter,request.Extension}.Concat(request.Extensions??[]).Concat(request.RuleIds??[]).Concat(request.Folders??[])
            .Any(value=>value is not null && !PreviewLayoutContract.WellFormed(value)))
            throw new ArgumentException("筛选文字无法识别，请重新输入。");
        string sort=request.Sort?.Trim().ToLowerInvariant() ?? "path";
        string column=sort switch{"path"=>"Path","name"=>"NameSort","type"=>"Extension","count"=>"MatchCount","size"=>"Size","modified"=>"ModifiedTicks","created"=>"CreatedTicks","accessed"=>"AccessedTicks","sequence"=>"Seq",
            _=>throw new ArgumentException("不支持该排序方式。")};
        if(request.Filter?.Length>1024 || request.Extension?.Length>64) throw new ArgumentException("筛选文字过长。");
        string? filter=string.IsNullOrEmpty(request.Filter)?null:request.Filter.ToUpperInvariant();
        string[] extensions=NormalizeExtensions(request),folders=NormalizeFolders(request.Folders),ruleIds=NormalizeRuleIds(request.RuleIds);
        long lastSequence;
        JobStatus jobStatus;
        using(var jobCommand=QueryCommand("SELECT LastSequence,Status FROM Job WHERE Id=$id",("$id",request.JobId)))
        using(var jobReader=jobCommand.ExecuteReader())
        {
            if(!jobReader.Read()) throw new KeyNotFoundException("任务不存在。");
            lastSequence=jobReader.GetInt64(0);
            jobStatus=(JobStatus)jobReader.GetInt32(1);
        }
        var cursor=ResultPageWire.DecodeCursor(request.Cursor);
        long boundary=ResultPageWire.ResolveBoundary(request.Boundary,cursor,lastSequence);
        var range=ResultFilterRange.Normalize(request.Range);
        var textFilters=ResultTextFilters.Copy(request.TextFilters);
        var annotationFilter=ResolveAnnotationFilter(request.AnnotationFilter,cursor);
        var normalized=request with{Boundary=boundary,Cursor=null,Filter=filter,Extension=null,Extensions=extensions,Range=range,
            TextFilters=textFilters,AnnotationFilter=annotationFilter,Folders=folders,RuleIds=ruleIds,Sort=sort,PageSize=Math.Min(request.PageSize,100),
            IncludeAll=request.View==ResultView.Legacy && request.IncludeAll,IssuesOnly=request.View==ResultView.Legacy && request.IssuesOnly};
        string queryHash=ResultPageWire.QueryFingerprint(normalized);
        string countHash=ResultPageWire.CountFingerprint(normalized);
        ResultPageWire.ValidateContinuation(cursor,sort,queryHash);
        bool filtered=filter is not null ||extensions.Length!=0 ||folders.Length!=0 ||ruleIds.Length!=0 ||range is not null ||textFilters is not null ||annotationFilter is not null
            ||normalized.IssuesOnly ||request.View!=ResultView.Legacy;
        string pageKey=queryHash+":"+request.Cursor;
        token.ThrowIfCancellationRequested();
        if(filtered &&filteredPages.TryGetValue(pageKey,out var cachedPage))
        {
            if(boundaryCounts.TryGetValue((request.JobId,boundary),out var cachedCounts))
                GetPathProjection(request,boundary,lastSequence,jobStatus,cachedCounts.Processed);
            var clone=CopyPage(cachedPage);token.ThrowIfCancellationRequested();return clone;
        }
        if(cursor is null && filter is { Length: > 0 } && !filter.Contains('\0'))
        {
            // Only reuse a complete first page of the immediately shorter filter at this same boundary.
            int last=filter.Length-1;
            if(char.IsLowSurrogate(filter[last]) && last>0 && char.IsHighSurrogate(filter[last-1])) last--;
            var parent=normalized with{Filter=last==0?null:filter[..last]};
            string parentHash=ResultPageWire.QueryFingerprint(parent);
            if(filteredPages.TryGetValue(parentHash+":",out var parentPage) && parentPage.NextCursor is null &&
                parentPage.Total>0 && parentPage.Total==parentPage.Items.Length &&
                TryRefinePage(parentPage,filter,token,out var refined))
            {
                token.ThrowIfCancellationRequested();
                CacheTotal(countHash,refined.Total);
                CachePage(pageKey,refined);
                return CopyPage(refined);
            }
        }
        string where=ValidAtBoundary;
        where+=request.View switch
        {
            ResultView.Found=>" AND c.MatchState=0",ResultView.Undetermined=>" AND c.MatchState=2",
            ResultView.Issues=>" AND "+IssueExpression+"=1",ResultView.All=>"",
            _=>(normalized.IncludeAll?"":" AND c.MatchState IN(0,2)")+(normalized.IssuesOnly?" AND "+IssueExpression+"=1":"")
        };
        var parameters=new List<(string,object?)>{("$job",request.JobId),("$boundary",boundary)};
        if (request.IssueGroup is { } issueGroup) where += " AND " + IssueGroupWhere(issueGroup, parameters);
        if(filter is not null && extensions.Length!=1) {where+=" AND instr(c.PathSearch,$filter)>0";parameters.Add(("$filter",filter));}
        if(extensions.Length!=0)
        {
            var names=extensions.Select((extension,i)=>{string name="$ext"+i;parameters.Add((name,extension));return name;});
            where+=" AND c.Extension IN("+string.Join(',',names)+")";
        }
        if(filter is not null && extensions.Length==1) {where+=" AND instr(c.PathSearch,$filter)>0";parameters.Add(("$filter",filter));}
        where+=ResultRangeWhere(range,parameters);
        where+=ResultTextFilterWhere(textFilters,parameters);
        where+=AnnotationFilterWhere(annotationFilter,parameters);
        bool cacheableEmptyFilter=filter is not null && !filter.Contains('\0');
        string? emptyFilterKey=cacheableEmptyFilter &&emptyFilters.Count!=0?ResultPageWire.EmptyFilterFingerprint(normalized):null;
        bool knownEmpty=emptyFilterKey is not null && emptyFilters.TryGetValue(emptyFilterKey,out var emptyFilter)
            && filter!.Contains(emptyFilter,StringComparison.Ordinal);
        bool EmptyInAll(PageRequest selection)
        {
            if(selection.View==ResultView.All)return false;
            var allKey=ResultPageWire.EmptyFilterFingerprint(selection with{View=ResultView.All,IncludeAll=false,IssuesOnly=false});
            return emptyFilters.TryGetValue(allKey,out var empty) && filter!.Contains(empty,StringComparison.Ordinal);
        }
        if(!knownEmpty && cacheableEmptyFilter && emptyFilters.Count!=0) knownEmpty=EmptyInAll(normalized);
        if(!knownEmpty && cacheableEmptyFilter && emptyFilters.Count!=0)
        {
            // Dropping AND filters only widens the selection at the same immutable boundary.
            int available=(extensions.Length!=0?1:0)|(folders.Length!=0?2:0)|(ruleIds.Length!=0?4:0);
            for(int subset=available;subset!=0 && !knownEmpty;subset=(subset-1)&available)
            {
                var wider=normalized with{Extensions=(subset&1)!=0?[]:extensions,
                    Folders=(subset&2)!=0?[]:folders,RuleIds=(subset&4)!=0?[]:ruleIds};
                var widerKey=ResultPageWire.EmptyFilterFingerprint(wider);
                knownEmpty=emptyFilters.TryGetValue(widerKey,out var empty) && filter!.Contains(empty,StringComparison.Ordinal)
                    || EmptyInAll(wider);
            }
        }
        var counts=GetBoundaryCounts(request.JobId,boundary,token);
        token.ThrowIfCancellationRequested();
        // Additional AND filters cannot add rows to an empty view at this immutable boundary.
        bool emptyPopulation=knownEmpty || counts.Processed==0 || request.View switch
        {
            ResultView.Found=>counts.Found==0,ResultView.Undetermined=>counts.Unknown==0,
            ResultView.Issues=>counts.Issues==0,
            ResultView.Legacy=>(!normalized.IncludeAll &&counts.Found==0 &&counts.Unknown==0)
                ||normalized.IssuesOnly &&counts.Issues==0,
            _=>false
        };
        if(folders.Length!=0 && !emptyPopulation)
        {
            var virtualCandidates = HasVirtualFolderCandidates(request.JobId, boundary, folders, token);
            var parts=folders.Select((folder,i)=>
            {
                string name="$folder"+i,prefix="$prefix"+i,upper="$upper"+i;
                string start=Path.EndsInDirectorySeparator(folder)?folder:folder+Path.DirectorySeparatorChar;
                parameters.Add((name,folder));parameters.Add((prefix,start));parameters.Add((upper,start[..^1]+"]"));
                var physical=$"c.Path={name} COLLATE BINARY OR(c.Path>={prefix} COLLATE BINARY AND c.Path<{upper} COLLATE BINARY)";
                var contained=virtualCandidates ? $" OR (c.MailAttachmentJson IS NOT NULL AND mail_folder_contains(c.Path,c.MailAttachmentJson,{name})) OR (c.ArchiveMemberJson IS NOT NULL AND archive_folder_contains(c.Path,c.ArchiveMemberJson,{name}))" : "";
                return "("+physical+contained+")";
            });
            where+=" AND ("+string.Join(" OR ",parts)+")";
            // SQLite BINARY bounds preserve non-BMP order; exact OR terms still exclude gaps and siblings.
            string lower=folders.Length==1?"$folder0":"min("+string.Join(',',Enumerable.Range(0,folders.Length).Select(i=>"$folder"+i+" COLLATE BINARY"))+")";
            string upperBound=folders.Length==1?"$upper0":"max("+string.Join(',',Enumerable.Range(0,folders.Length).Select(i=>"$upper"+i+" COLLATE BINARY"))+")";
            var envelope=$"c.Path>={lower} COLLATE BINARY AND c.Path<{upperBound} COLLATE BINARY";
            where+=virtualCandidates ? $" AND (({envelope}) OR c.MailAttachmentJson IS NOT NULL OR c.ArchiveMemberJson IS NOT NULL)" : " AND "+envelope;
        }
        if(ruleIds.Length!=0)
        {
            var names=ruleIds.Select((id,i)=>{string name="$rule"+i;parameters.Add((name,id));return name;});
            where+=" AND EXISTS(SELECT 1 FROM RuleCheck r WHERE r.Seq=c.Seq AND r.MatchState=0 AND r.RuleId IN("+string.Join(',',names)+"))";
        }
        bool sparseRules=false;
        if(!emptyPopulation && ruleIds.Length!=0)
        {
            const int maximumRuleFacts=512;
            string names=string.Join(',',Enumerable.Range(0,ruleIds.Length).Select(i=>"$rule"+i));
            // Global sequences below this job's first record cannot belong to this job.
            string candidates=$"SELECT r.Seq FROM RuleCheck r INDEXED BY ix_rule_match WHERE r.RuleId IN({names}) AND r.MatchState=0 AND r.Seq>=(SELECT min(first.Seq) FROM CheckRecord first INDEXED BY ix_check_sequence WHERE first.JobId=$job) AND r.Seq<=$boundary";
            var probeParameters=parameters.Where(parameter=>parameter.Item1 is "$job" or "$boundary" || parameter.Item1.StartsWith("$rule",StringComparison.Ordinal)).ToArray();
            using var probe=QueryCommand($"SELECT count(*) FROM ({candidates} LIMIT {maximumRuleFacts+1})",probeParameters);
            sparseRules=Convert.ToInt64(probe.ExecuteScalar(),CultureInfo.InvariantCulture)<=maximumRuleFacts;
            token.ThrowIfCancellationRequested();
            if(sparseRules)where+=" AND c.Seq IN("+candidates+")";
        }
        var hasNameFilter = textFilters?.Any(value => value.Field == ResultTextField.Name) == true;
        var projection=GetPathProjection(request,boundary,lastSequence,jobStatus,counts.Processed);
        // Keep the size seek for small candidate sets. Path bounds already use the covering index.
        var sparseNames = !emptyPopulation && !sparseRules ? ProbeSparseName(request.JobId, textFilters, token) : null;
        // Leave room for paging parameters on SQLite builds with a 999-variable limit.
        if (sparseNames is { Length: > 0 } && parameters.Count + sparseNames.Length > 900) sparseNames = null;
        if (sparseNames is { Length: 0 }) emptyPopulation = true;
        else if (sparseNames is { Length: > 0 })
        {
            var candidateKeys = sparseNames.Select((sequence, index) =>
            {
                var key = "$nameCandidate" + index;
                parameters.Add((key, sequence));
                return key;
            });
            where += " AND c.Seq IN(" + string.Join(',', candidateKeys) + ")";
        }
        string? selectiveIndex = sparseRules || sparseNames is { Length: > 0 } ? "NOT INDEXED" : null;
        if (selectiveIndex is null && !emptyPopulation && counts.Processed > SizeSeekCandidateLimit &&
            folders.Length == 0 && range is { HasSize: true } && HasSmallSizeCandidateSet(request.JobId, range, token))
            selectiveIndex = "INDEXED BY ix_check_size";
        // The path index does not cover NameSort. Count broad name matches in
        // sequence order for contiguous table reads, keeping path seeks for folder scopes.
        var countIndex = selectiveIndex ?? (folders.Length == 0 && counts.Processed > SortedPageCandidateLimit && hasNameFilter
            ? "INDEXED BY ix_check_sequence" : null);
        var rows=new List<ResultItem>();
        PackedHits? projected=null;
        if(projection is not null && selectiveIndex is null && !emptyPopulation && (filter is not null || textFilters is not null) &&
            folders.Length==0 && ruleIds.Length==0 && range is not { HasHits: true } &&
            (sort=="path" || !totals.ContainsKey(countHash)) && (!hasNameFilter || !preview))
        {
            // Preserve the fast preview and use the full covering scan for the exact count.
            var names = hasNameFilter ? BuildNameMatches(request.JobId,boundary,textFilters!,token) : null;
            if(!hasNameFilter || names is not null)
            {
                projected=projection.Read(normalized,filter ?? "",extensions,counts.Processed,token,names);
                if(projected is null) RejectPathProjection();
                else if(sort=="path" && !ReadProjectedPage(projected,where,parameters,rows,token)) projected=null;
            }
        }
        if(!preview && projected is null && pathPreview is { } seen && seen.Key==pageKey)
        {
            if(!totals.TryGetValue(countHash,out var exactTotal))
            {
                // The frozen prefix already includes the lookahead row, even if the response trimmed visible rows.
                string remaining=where+" AND (c.Path,c.ItemId)"+(normalized.Descending?"<":">")+"($seenPath,$seenId)";
                parameters.Add(("$seenPath",seen.LastPath));parameters.Add(("$seenId",seen.LastId));
                exactTotal=checked(seen.Counted+QueryCount(remaining,parameters,countIndex));
            }
            token.ThrowIfCancellationRequested();
            return CompletePage(seen.Page with{Total=exactTotal});
        }
        bool projectedPage=projected is not null && sort=="path";
        bool narrowed=filter is not null ||extensions.Length!=0 ||folders.Length!=0 ||ruleIds.Length!=0 ||range is not null ||textFilters is not null ||annotationFilter is not null || request.IssueGroup is not null;
        bool pageBeforeCount=projected is null && !emptyPopulation && (preview || cursor is null &&(sort=="path" ||sparseRules ||counts.Processed<=normalized.PageSize) &&!totals.ContainsKey(countHash)
            &&narrowed);
        long total=projected?.Total ?? (emptyPopulation ||pageBeforeCount?0:GetTotal(normalized,countHash,where,parameters,counts,countIndex));
        token.ThrowIfCancellationRequested();
        var nameKeys=sort is "name" or "type"?new List<string>():null;
        if(!projectedPage && (pageBeforeCount ||total!=0))
        {
            string index=sort switch{"path"=>"ix_check_path","name"=>"ix_check_name","type"=>"ix_check_type","count"=>"ix_check_count","size"=>"ix_check_size","modified"=>"ix_check_modified","created"=>"ix_check_created","accessed"=>"ix_check_accessed",_=>"ix_check_sequence"};
            string orderColumn=sort=="count"?CountSortExpression:
                sort is "created" or "accessed"?$"coalesce(c.{column},-1)":
                sort is "name" or "type"?$"c.{column} COLLATE BINARY":$"c.{column}";
            string orderId=sort is "name" or "type"?"c.ItemId COLLATE BINARY":"c.ItemId";
            bool usePathIndex=!preview && filtered && sort!="path" && total<Math.Max(1000,counts.Processed/4);
            string after="";
            if(cursor is not null)
            {
                after=$" AND ({orderColumn},{orderId}){(request.Descending?"<":">")}($after,$afterId)";
                parameters.Add(("$after",sort is "path" or "name" or "type"?cursor.Text:cursor.Number));parameters.Add(("$afterId",cursor.Id));
            }
            var pageParameters=parameters.Append(("$take",(object?)(normalized.PageSize+1))).ToArray();
            string direction=request.Descending?"DESC":"ASC";
            string order=$"{orderColumn} {direction},{orderId} {direction}";
            if(usePathIndex && selectiveIndex is null && counts.Processed>SortedPageCandidateLimit && total>normalized.PageSize &&
                total*(double)SortedPageCandidateLimit>=counts.Processed*(normalized.PageSize+1d))
            {
                // A full page plus its lookahead from the sorted prefix is also the exact page.
                ReadPage($"""
                    candidates AS MATERIALIZED(
                        SELECT c.Seq FROM CheckRecord c INDEXED BY {index} WHERE c.JobId=$job{after}
                        ORDER BY {order} LIMIT {SortedPageCandidateLimit}),
                    """, "candidates CROSS JOIN CheckRecord c ON c.Seq=candidates.Seq");
            }
            if(rows.Count<=normalized.PageSize)
            {
                token.ThrowIfCancellationRequested();
                rows.Clear(); nameKeys?.Clear();
                string indexHint=selectiveIndex ?? "INDEXED BY "+(usePathIndex?"ix_check_path":index);
                ReadPage("",$"CheckRecord c {indexHint}");
            }

            void ReadPage(string candidates,string source)
            {
                using var cmd=QueryCommand($"""
                    WITH {candidates}page AS MATERIALIZED(
                        SELECT c.Seq,c.ItemId,{orderColumn} AS SortKey FROM {source} WHERE {where}{after}
                        ORDER BY {order} LIMIT $take)
                    SELECT {Columns},'[]',page.SortKey FROM page JOIN CheckRecord c ON c.Seq=page.Seq
                    ORDER BY page.SortKey{(sort is "name" or "type"?" COLLATE BINARY":"")} {direction},page.ItemId{(sort is "name" or "type"?" COLLATE BINARY":"")} {direction}
                    """,pageParameters);
                using var reader=cmd.ExecuteReader();
                while(reader.Read())
                {
                    token.ThrowIfCancellationRequested();var item=ReadItem(reader);
                    if(nameKeys is not null)
                    {
                        var sortKey=reader.GetString(30);
                        var expectedKey=sort=="name"?item.Name:item.IsDirectory?DirectoryExtensionKey:item.Extension;
                        if(!string.Equals(sortKey,expectedKey,StringComparison.Ordinal)) throw new InvalidDataException("排序记录不一致，原数据已保留。");
                        nameKeys.Add(sortKey);
                    }
                    rows.Add(item);
                }
            }
            if(pageBeforeCount)
            {
                token.ThrowIfCancellationRequested();
                // Infer exhaustion from raw SQL rows, before the response byte budget can shorten the page.
                total=preview || rows.Count<=normalized.PageSize?rows.Count:GetTotal(normalized,countHash,where,parameters,counts,countIndex);
            }
        }
        LoadRuleResults(queryConnection,rows,token);
        bool rememberPrefix=preview && projected is null && sort=="path" && narrowed && rows.Count>normalized.PageSize;
        var page=ResultPageWire.BuildPage(rows,normalized,queryHash,total,counts,nameKeys,reserveExactTotal:rememberPrefix);
        token.ThrowIfCancellationRequested();
        if(preview && projected is null)
        {
            if(rememberPrefix)
            {
                var last=rows[^1];
                pathPreview=new(pageKey,CopyPage(page),rows.Count,last.Path,last.Id);
            }
            return page;
        }
        return CompletePage(page);

        ResultPage CompletePage(ResultPage result)
        {
            // Publish only completed queries; interrupted COUNT/page work never populates these caches.
            if(pathPreview?.Key==pageKey)pathPreview=null;
            CacheTotal(countHash,result.Total);
            if(result.Total==0 && cacheableEmptyFilter)
            {
                emptyFilterKey ??= ResultPageWire.EmptyFilterFingerprint(normalized);
                if(!emptyFilters.ContainsKey(emptyFilterKey))
                {
                    if(emptyFilterKeys.Count==64)emptyFilters.Remove(emptyFilterKeys.Dequeue());
                    emptyFilterKeys.Enqueue(emptyFilterKey);
                }
                if(!emptyFilters.TryGetValue(emptyFilterKey,out var oldFilter) || oldFilter.Contains(filter!,StringComparison.Ordinal))
                    emptyFilters[emptyFilterKey]=filter!;
            }
            var key=(request.JobId,boundary);
            if(!boundaryCounts.ContainsKey(key))
            {
                if(boundaryKeys.Count==64)boundaryCounts.Remove(boundaryKeys.Dequeue());
                boundaryCounts.Add(key,counts);boundaryKeys.Enqueue(key);
            }
            if(filtered)CachePage(pageKey,result);
            return result;
        }
    }

    private long GetTotal(PageRequest request,string hash,string where,List<(string,object?)> parameters,SnapshotCounts counts,string? selectiveIndex)
    {
        if(totals.TryGetValue(hash,out long cached))return cached;
        bool simple=request.Filter is null &&request.Extensions!.Length==0 &&request.Folders!.Length==0 &&request.RuleIds!.Length==0 &&request.Range is null &&request.TextFilters is null &&request.AnnotationFilter is null && request.IssueGroup is null;
        if(simple)
        {
            if(request.View==ResultView.Found)return counts.Found;
            if(request.View==ResultView.Undetermined)return counts.Unknown;
            if(request.View==ResultView.All)return counts.Processed;
            if(request.View==ResultView.Issues ||request.IncludeAll && request.IssuesOnly)return counts.Issues;
            if(!request.IssuesOnly)return request.IncludeAll?counts.Processed:counts.Found+counts.Unknown;
        }
        return QueryCount(where,parameters,selectiveIndex);
    }

    private SnapshotCounts GetBoundaryCounts(string job,long boundary,CancellationToken token)
    {
        if(boundary==0)return new(0,0,0,0);
        if(boundaryCounts.TryGetValue((job,boundary),out var cached))return cached;
        token.ThrowIfCancellationRequested();
        using var checkpoint=QueryCommand("SELECT Processed,Matches,Undetermined,Issues FROM Checkpoint WHERE JobId=$job AND Seq=$boundary",("$job",job),("$boundary",boundary));
        using(var reader=checkpoint.ExecuteReader())if(reader.Read())return new(reader.GetInt64(0),reader.GetInt64(1),reader.GetInt64(2),reader.GetInt64(3));
        if(TryGetBoundaryDelta(job,boundary,token,out var counts))return counts;
        using var aggregate=QueryCommand($"SELECT count(*),coalesce(sum(c.MatchState=0),0),coalesce(sum(c.MatchState=2),0),coalesce(sum({IssueExpression}),0) FROM CheckRecord c INDEXED BY ix_check_path WHERE {ValidAtBoundary}",("$job",job),("$boundary",boundary));
        using var result=aggregate.ExecuteReader();result.Read();token.ThrowIfCancellationRequested();
        return new(result.GetInt64(0),result.GetInt64(1),result.GetInt64(2),result.GetInt64(3));
    }

    private bool TryGetBoundaryDelta(string job,long boundary,CancellationToken token,out SnapshotCounts counts)
    {
        const int maximumFacts=2048;
        long previous=0;counts=new(0,0,0,0);token.ThrowIfCancellationRequested();
        using(var checkpoint=QueryCommand("SELECT Seq,Processed,Matches,Undetermined,Issues FROM Checkpoint WHERE JobId=$job AND Seq<$boundary ORDER BY Seq DESC LIMIT 1",("$job",job),("$boundary",boundary)))
        using(var reader=checkpoint.ExecuteReader())
            if(reader.Read())
            {
                previous=reader.GetInt64(0);
                counts=new(reader.GetInt64(1),reader.GetInt64(2),reader.GetInt64(3),reader.GetInt64(4));
            }
        token.ThrowIfCancellationRequested();
        using(var range=QueryCommand($"SELECT Seq FROM CheckRecord INDEXED BY ix_check_sequence WHERE JobId=$job AND Seq>$previous AND Seq<=$boundary LIMIT {maximumFacts+1}",("$job",job),("$previous",previous),("$boundary",boundary)))
        using(var reader=range.ExecuteReader())
        {
            int facts=0;
            while(reader.Read())
            {
                token.ThrowIfCancellationRequested();
                if(++facts>maximumFacts)return false;
            }
        }
        // Facts/checkpoints through boundary are immutable after Query observes LastSequence.
        // Each new fact adds its vector and removes its immediate predecessor; repeated checks cancel.
        // Future commits only change derived NextSeq, which this delta deliberately does not read.
        token.ThrowIfCancellationRequested();
        string newIssue=IssueExpression.Replace("c.","n."),oldIssue=IssueExpression.Replace("c.","p.");
        using var delta=QueryCommand($"""
            SELECT coalesce(sum(1-(p.Seq IS NOT NULL)),0),
                coalesce(sum((n.MatchState=0)-coalesce(p.MatchState=0,0)),0),
                coalesce(sum((n.MatchState=2)-coalesce(p.MatchState=2,0)),0),
                coalesce(sum({newIssue}-coalesce({oldIssue},0)),0)
            FROM CheckRecord n INDEXED BY ix_check_sequence
            LEFT JOIN CheckRecord p ON p.Seq=(SELECT q.Seq FROM CheckRecord q INDEXED BY ix_check_item
                WHERE q.JobId=n.JobId AND q.ItemId=n.ItemId AND q.Seq<n.Seq ORDER BY q.Seq DESC LIMIT 1)
            WHERE n.JobId=$job AND n.Seq>$previous AND n.Seq<=$boundary
            """,("$job",job),("$previous",previous),("$boundary",boundary));
        using var result=delta.ExecuteReader();result.Read();token.ThrowIfCancellationRequested();
        counts=new(counts.Processed+result.GetInt64(0),counts.Found+result.GetInt64(1),
            counts.Unknown+result.GetInt64(2),counts.Issues+result.GetInt64(3));
        return true;
    }

    private void CacheTotal(string hash,long total)
    {
        if(totals.ContainsKey(hash))return;
        if(totals.Count==64)totals.Remove(totalKeys.Dequeue());
        totals.Add(hash,total);totalKeys.Enqueue(hash);
    }
    private sealed record SnapshotCounts(long Processed,long Found,long Unknown,long Issues);

    public ResultItem? GetItem(string jobId,string itemId,long? sequence=null) =>
        GetItem(jobId,itemId,sequence,CancellationToken.None);

    public ResultItem? GetItem(string jobId,string itemId,long? sequence,CancellationToken cancellationToken)
    {
        return QueryRecheckInput(cancellationToken,()=>
        {
            using var cmd=sequence is null
                ? QueryCommand($"SELECT {Columns},c.Locations FROM CurrentResult v "+
                    "JOIN CheckRecord c ON c.Seq=v.Seq WHERE v.JobId=$job AND v.ItemId=$item",
                    ("$job",jobId),("$item",itemId))
                : QueryCommand($"SELECT {Columns},c.Locations FROM CheckRecord c WHERE c.JobId=$job AND c.ItemId=$item AND c.Seq=$seq",
                    ("$job",jobId),("$item",itemId),("$seq",sequence));
            ResultItem? item;
            using(var r=cmd.ExecuteReader())item=r.Read()?ReadItem(r):null;
            cancellationToken.ThrowIfCancellationRequested();
            if(item is null)return null;
            var rows=new List<ResultItem>{item};LoadRuleResults(queryConnection,rows,cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();return rows[0];
        });
    }

    // Historical MCP prototype: a known sequence must also be the visible version
    // at the fixed boundary. This does not itself grant access to the result.
    internal ResultItem? GetItemAtBoundary(string jobId,string itemId,long sequence,long boundary,CancellationToken cancellationToken)
    {
        if(!McpIdentity.IsValid(jobId) || !McpIdentity.IsValid(itemId) || sequence<=0 || boundary<sequence)
            throw new ArgumentException("历史结果范围无效。");
        return QueryRecheckInput(cancellationToken,()=>
        {
            using var cmd=QueryCommand($"SELECT {Columns},c.Locations FROM CheckRecord c WHERE {ValidAtBoundary} AND c.ItemId=$item AND c.Seq=$seq",
                ("$job",jobId),("$item",itemId),("$seq",sequence),("$boundary",boundary));
            ResultItem? item;
            using(var reader=cmd.ExecuteReader())item=reader.Read()?ReadItem(reader):null;
            cancellationToken.ThrowIfCancellationRequested();
            if(item is null)return null;
            var rows=new List<ResultItem>{item};LoadRuleResults(queryConnection,rows,cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();return rows[0];
        });
    }
    private static ResultItem ReadItem(SqliteDataReader r, bool validateMetadata = true)
    {
        var item=new ResultItem
        {
        Id=r.GetString(0),JobId=r.GetString(1),Path=r.GetString(2),Size=r.GetInt64(3),
        Modified=new DateTimeOffset(r.GetInt64(4),TimeSpan.Zero),Match=(MatchStatus)r.GetInt32(5),
        Coverage=(ReadCoverage)r.GetInt32(6),MatchCount=r.GetInt64(7),CountComplete=r.GetInt64(8)!=0,
        Reason=r.IsDBNull(9)?null:r.GetString(9),Provider=r.IsDBNull(10)?null:r.GetString(10),
        Sequence=r.GetInt64(11),SourceHash=r.IsDBNull(12)?null:r.GetString(12),
        IsDirectory=ReadIsDirectory(r.GetInt64(13)),FileHashes=ReadFileHashes(r,14),MetadataMatches=ReadMetadataMatches(r,15),
        DeferredSearch=ReadDeferred(r,16),Recheck=ReadRecheck(r,17,18),
        ScanLayoutIdentity=r.IsDBNull(19)?null:r.GetString(19),
        ArchiveMember=ReadArchiveMember(r,20),MailAttachment=ReadMailAttachment(r,21),
        CreatedUtc=ReadResultDate(r,22),AccessedUtc=ReadResultDate(r,23),
        SelectedContentSource=ReadSelectedContentSource(r,24),
        JointContentRejection=ReadJointContentRejection(r,25),
        LinkedSource=ReadLinkedSource(r,26),FailureKind=ReadFailureKind(r,27),
        LegacyMailName=r.GetInt64(28)!=0,
        Locations=JsonSerializer.Deserialize<MatchLocation[]>(r.GetString(29),Protocol.Json)!
        };
        if (!ContentReadFailureContract.IsValid(item))
            throw new InvalidDataException("读取原因与结果状态不一致，原数据已保留。");
        try { item=item with{ArchiveMember=CopyArchiveMember(item)}; }
        catch(ArgumentException error){throw new InvalidDataException("压缩包成员记录无效，原数据已保留。",error);}
        try { if (item.MailAttachment is not null) item=item with{MailAttachment=MailAttachmentContract.CopyResult(item)}; }
        catch(ArgumentException error){throw new InvalidDataException("邮件附件记录无效，原数据已保留。",error);}
        try { SelectedContentSourceContract.Validate(item); }
        catch(ArgumentException error){throw new InvalidDataException("文字来源记录与结果不一致，原数据已保留。",error);}
        try { ValidateFileHashResult(item); }
        catch(ArgumentException error){throw new InvalidDataException("文件校验记录无效，原数据已保留。",error);}
        if (validateMetadata)
        {
            try { item=item with{MetadataMatches=CopyMetadataMatches(item)}; }
            catch(ArgumentException error){throw new InvalidDataException("文件名或所在位置的匹配依据无效，原数据已保留。",error);}
        }
        try { DeferredTextContract.ValidateResult(item); }
        catch(ArgumentException error){throw new InvalidDataException("按需检查记录无效，原数据已保留。",error);}
        return item;
    }

    private static FileHashValue[]? ReadFileHashes(SqliteDataReader reader,int ordinal)
    {
        if(reader.IsDBNull(ordinal))return null;
        try
        {
            return FileHashContract.CopyValues(JsonSerializer.Deserialize<FileHashValue[]>(reader.GetString(ordinal),Protocol.Json)!);
        }
        catch(Exception error) when(error is JsonException or ArgumentException)
        {throw new InvalidDataException("文件校验摘要无效，原数据已保留。",error);}
    }

    private static FileHashValue[]? ValidateFileHashResult(ResultItem item)
    {
        if((item.FileHashes is not null || item.Provider==FileHashContract.Provider) &&
            (!Enum.IsDefined(item.Match) || !Enum.IsDefined(item.Coverage)))
            throw new ArgumentException("文件校验结果状态无效。");
        if(item.FileHashes is null)
        {
            if(item.Provider==FileHashContract.Provider && item.Match!=MatchStatus.Undetermined && item.Coverage==ReadCoverage.Complete)
                throw new ArgumentException("完整文件校验结果缺少摘要。");
            return null;
        }
        var values=FileHashContract.CopyValues(item.FileHashes);
        if(item.IsDirectory || item.Provider!=FileHashContract.Provider || item.MatchCount!=0 || item.Locations.Length!=0 ||
            item.RuleResults.Any(rule=>!Enum.IsDefined(rule.Match) || rule.MatchCount!=0 || rule.CountComplete!=item.CountComplete ||
                (item.Match==MatchStatus.Undetermined?rule.Match!=MatchStatus.Undetermined:rule.Match==MatchStatus.Undetermined)) ||
            !FileHashContract.IsValue(item.SourceHash,FileHashAlgorithm.Sha256) ||
            values.Any(value=>value.Algorithm==FileHashAlgorithm.Sha256 && !StringComparer.OrdinalIgnoreCase.Equals(value.Value,item.SourceHash)) ||
            item.Match==MatchStatus.Undetermined && (item.Coverage==ReadCoverage.Complete || item.CountComplete) ||
            item.Match!=MatchStatus.Undetermined && (item.Coverage!=ReadCoverage.Complete || !item.CountComplete || !string.IsNullOrWhiteSpace(item.Reason)))
            throw new ArgumentException("文件校验结果不能包含正文命中、无效摘要或尚未确认的匹配结论。");
        return values;
    }

    private static bool ReadIsDirectory(long value) => value switch
    {
        0=>false,1=>true,_=>throw new InvalidDataException("结果类型记录无效，原数据已保留。")
    };

    private static void LoadRuleResults(SqliteConnection source,List<ResultItem> rows,CancellationToken token)
    {
        if(rows.Count==0)return;
        using var cmd=source.CreateCommand();
        var names=rows.Select((item,i)=>{string name="$s"+i;cmd.Parameters.AddWithValue(name,item.Sequence);return name;});
        cmd.CommandText="SELECT Seq,RuleId,MatchState,MatchCount,CountComplete FROM RuleCheck WHERE Seq IN("+string.Join(',',names)+") ORDER BY Seq,RuleId";
        var rules=new Dictionary<long,List<RuleResult>>();
        using(var r=cmd.ExecuteReader())while(r.Read())
        {
            token.ThrowIfCancellationRequested();long seq=r.GetInt64(0);
            if(!rules.TryGetValue(seq,out var list))rules.Add(seq,list=[]);
            list.Add(new(r.GetString(1),(MatchStatus)r.GetInt32(2),r.GetInt64(3),r.GetInt32(4)!=0));
        }
        for(int i=0;i<rows.Count;i++)if(rules.TryGetValue(rows[i].Sequence,out var list))rows[i]=rows[i] with{RuleResults=list.ToArray()};
        foreach(var row in rows.Where(row=>UnselectedContentSource.IsJoint(row.Provider)))
        {
            try { UnselectedContentSource.Validate(row); }
            catch(ArgumentException error){throw new InvalidDataException("未选定文字来源的规则记录无效，原数据已保留。",error);}
        }
        foreach(var row in rows)
        {
            try { ValidateFileHashResult(row); }
            catch(ArgumentException error){throw new InvalidDataException("文件校验规则记录无效，原数据已保留。",error);}
        }
        ValidateJointContentRequests(source,rows,token);
        ValidateMetadataRequests(source,rows,token);
        ValidateDeferredRequests(source,rows,token);
    }

    private static string[] NormalizeExtensions(PageRequest request)
    {
        if(request.Extensions?.Length>256)throw new ArgumentException("文件类型过多。");
        var values=(request.Extensions??[]).ToList();
        if(!string.IsNullOrWhiteSpace(request.Extension))values.Add(request.Extension);
        return values.Select(value=>
        {
            if(value is null)throw new ArgumentException("文件类型无效。");
            string extension=value.Trim();if(extension.StartsWith("*."))extension=extension[1..];
            if(extension.Length>64 ||extension.IndexOfAny(['*','?','/','\\',':'])>=0)throw new ArgumentException("文件类型无效。");
            return extension.Length==0 ||extension=="."?"":(extension.StartsWith('.')?extension:"."+extension).ToLowerInvariant();
        }).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
    }
    private static string[] NormalizeFolders(string[]? values)
    {
        if(values?.Length>64)throw new ArgumentException("文件夹过多。");
        return (values??[]).Select(value=>
        {
            if(string.IsNullOrWhiteSpace(value)||value.Length>32768||!Path.IsPathFullyQualified(value)
                ||value.StartsWith(@"\\",StringComparison.Ordinal))throw new ArgumentException("请选择完整的本机文件夹路径。");
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(value));
        }).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
    }
    private static string[] NormalizeRuleIds(string[]? values)
    {
        if(values?.Length>64 ||values?.Any(id=>id is null ||id.Length>256||id.Length!=0&&string.IsNullOrWhiteSpace(id))==true)
            throw new ArgumentException("规则选择无效或过多。");
        return (values??[]).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
    }

    private static void EnsureListItemFits(ResultItem item)
    {
        var request=new PageRequest(item.JobId,Boundary:long.MaxValue,Sort:"path");
        var list=item with{Locations=[],Sequence=long.MaxValue};
        var page=new ResultPage([list],long.MaxValue,ResultPageWire.EncodeCursor(list,request,new string('F',64)),long.MaxValue)
            {FoundTotal=long.MaxValue,UndeterminedTotal=long.MaxValue};
        if(JsonSerializer.SerializeToUtf8Bytes(page,Protocol.Json).Length>PagePayloadBudget)
            throw new ArgumentException("单项结果说明过长，无法安全显示。");
    }
    private static ResultPage CopyPage(ResultPage page)=>page with{Items=page.Items.Select(item=>item with{JointContentRejection=JointContentRejectionCodec.Copy(item.JointContentRejection),RuleResults=item.RuleResults.ToArray(),FileHashes=item.FileHashes?.ToArray(),MetadataMatches=CloneMetadataMatches(item.MetadataMatches),
        DeferredSearch=item.DeferredSearch is null?null:DeferredTextContract.Copy(item.DeferredSearch),Recheck=item.Recheck is null?null:item.Recheck with{}}).ToArray()};
    public RuleSet[] GetRules()
    {
        queryGate.Wait();
        try
        {
            Ready();using var cmd=QueryCommand("""
                SELECT r.Json,t.NameText,t.BodyText FROM RuleSet r
                LEFT JOIN RuleTextSources t ON t.RuleId=r.Id ORDER BY r.Position,r.Id
                """);
            using var r=cmd.ExecuteReader();var rules=new List<RuleSet>();
            while(r.Read())
            {
                var rule=JsonSerializer.Deserialize<RuleSet>(r.GetString(0),Protocol.Json)!;
                rule=HasNameRuleFields(rule)?CopyNameRule(rule,false):rule;
                var loaded = rule with
                {
                    NameTextSource = r.IsDBNull(1) || rule.NameCondition is null ? null : ReadRuleText(r.GetString(1), RuleTextSource.NameKey(rule.NameCondition)),
                    BodyTextSource = r.IsDBNull(2) || rule.NameOnly ? null : ReadRuleText(r.GetString(2), RuleTextSource.BodyKey(rule.Condition))
                };
                try { ReferenceFileListRules.Validate(loaded); }
                catch (Exception error) when (error is ArgumentException or InvalidDataException)
                { throw new InvalidDataException("保存的FILELIST规则来源无法核对，原记录未修改。", error); }
                rules.Add(loaded);
            }
            return rules.ToArray();
        }
        finally { queryGate.Release(); }
    }
    public void SaveRules(IReadOnlyList<RuleSet> rules)
    {
        ArgumentNullException.ThrowIfNull(rules);
        if(rules.Count>RuleSaveContract.MaximumRules) throw new ArgumentException("规则集数量过多。");
        var values=new List<(string Id,string Json,string? NameText,string? BodyText)>();
        var ids=new HashSet<string>(StringComparer.Ordinal);
        foreach(var rule in rules)
        {
            ArgumentNullException.ThrowIfNull(rule);ValidateId(rule.Id);
            if(!ids.Add(rule.Id) || string.IsNullOrWhiteSpace(rule.Name) ||rule.Name.Length>200 ||rule.Condition is null)
                throw new ArgumentException("规则集名称或标识不正确。");
            var template=HasNameRuleFields(rule)?CopyNameRule(rule,true):
                LegacyFuzzyBudget.Exceeded147(rule.Condition)?RuleTemplates.CopyRuleExpandedLegacy(rule,true):rule;
            if (LegacyFuzzyBudget.Exceeded147(template.Condition)) RuleTemplates.ValidateRuleExpandedLegacy(template);
            RuleTextSources.ValidateExpandedLegacy(template);
            string json=JsonSerializer.Serialize(template.ForExecution(),Protocol.Json);
            if(Encoding.UTF8.GetByteCount(json)>Protocol.MaxFrameBytes) throw new ArgumentException("规则集过大。");
            values.Add((rule.Id,json,
                template.NameTextSource is { } name ? WriteRuleText(RuleTextSource.NameKey(template.NameCondition!),name) : null,
                template.BodyTextSource is { } body ? WriteRuleText(RuleTextSource.BodyKey(template.Condition),body) : null));
        }
        lock(gate)
        {
            ReadyWrite();using var tx=connection.BeginTransaction();
            PreserveUnreadableRuleText(values, tx);
            Execute("DELETE FROM RuleTextSources WHERE RuleId IN (SELECT Id FROM RuleSet)",tx);
            Execute("DELETE FROM RuleSet",tx);
            for(int i=0;i<values.Count;i++) Execute("INSERT INTO RuleSet VALUES($id,$position,$json)",tx,
                ("$id",values[i].Id),("$position",i),("$json",values[i].Json));
            foreach (var value in values)
                if (value.NameText is not null || value.BodyText is not null)
                    Execute("INSERT INTO RuleTextSources(RuleId,NameText,BodyText) VALUES($id,$name,$body)",tx,
                        ("$id",value.Id),("$name",value.NameText),("$body",value.BodyText));
            tx.Commit();
        }
    }

    private void PreserveUnreadableRuleText(List<(string Id,string Json,string? NameText,string? BodyText)> values, SqliteTransaction tx)
    {
        var positions = values.Select((value, index) => (value.Id, index)).ToDictionary(value => value.Id, value => value.index, StringComparer.Ordinal);
        using var cmd = Command("""
            SELECT t.RuleId,r.Json,t.NameText,t.BodyText FROM RuleTextSources t
            LEFT JOIN RuleSet r ON t.RuleId=r.Id
            WHERE r.Id IS NULL OR t.NameText IS NOT NULL OR t.BodyText IS NOT NULL
            """, tx);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            if (!positions.TryGetValue(reader.GetString(0), out var index)) continue;
            if (reader.IsDBNull(1))
                throw new RuleTextPreservationException();
            var value = values[index];
            if ((value.NameText is not null || reader.IsDBNull(2)) && (value.BodyText is not null || reader.IsDBNull(3))) continue;
            var previous = JsonSerializer.Deserialize<RuleSet>(reader.GetString(1), Protocol.Json)
                ?? throw new InvalidDataException("已保存的规则无法读取，原记录未修改。");
            var requested = JsonSerializer.Deserialize<RuleSet>(value.Json, Protocol.Json)
                ?? throw new InvalidDataException("待保存的规则无法读取，原记录未修改。");
            if (value.NameText is null && !reader.IsDBNull(2))
            {
                var raw = reader.GetString(2);
                if (previous.NameCondition is null || ReadRuleText(raw, RuleTextSource.NameKey(previous.NameCondition)) is null)
                {
                    if (requested.NameCondition is not null && ReadRuleText(raw, RuleTextSource.NameKey(requested.NameCondition)) is not null)
                        throw new RuleTextPreservationException();
                    value.NameText = raw;
                }
            }
            if (value.BodyText is null && !reader.IsDBNull(3))
            {
                var raw = reader.GetString(3);
                if (requested.BodyFileListSnapshot is null &&
                    (previous.NameOnly || previous.Condition is null || ReadRuleText(raw, RuleTextSource.BodyKey(previous.Condition)) is null))
                {
                    if (!requested.NameOnly && requested.Condition is not null && ReadRuleText(raw, RuleTextSource.BodyKey(requested.Condition)) is not null)
                        throw new RuleTextPreservationException();
                    value.BodyText = raw;
                }
            }
            values[index] = value;
        }
    }

    private sealed record SavedRuleText(string ConditionKey, RuleTextSource Source);

    private static string WriteRuleText(string key, RuleTextSource source)
    {
        var json = JsonSerializer.Serialize(new SavedRuleText(key, source), Protocol.Json);
        if (Encoding.UTF8.GetByteCount(json) > Protocol.MaxFrameBytes) throw new ArgumentException("词表原文过大，请拆分后再导入。");
        return json;
    }

    private static RuleTextSource? ReadRuleText(string value, string expectedKey)
    {
        try
        {
            if (value.Length > Protocol.MaxFrameBytes) return null;
            var saved = JsonSerializer.Deserialize<SavedRuleText>(value, Protocol.Json);
            if (saved is null || saved.Source is null || saved.ConditionKey != expectedKey) return null;
            _ = saved.Source.ReadBytes();
            return saved.Source;
        }
        catch (Exception error) when (error is JsonException or ArgumentException) { return null; }
    }
    private static bool HasNameRuleFields(RuleSet rule)=>rule.NameCondition is not null || rule.NameOnly ||
        rule.NameMatchCase || rule.NameScope!=FileNameScope.Name;
    private static RuleSet CopyNameRule(RuleSet rule,bool template)
    {
        var copy=RuleTemplates.CopyRuleExpandedLegacy(rule,template);
        RuleTemplates.ValidateRuleExpandedLegacy(copy);
        return copy;
    }
    private static ScanRequest CopyStoredRequest(ScanRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if(!Enum.IsDefined(request.ProcessingStrategy)) throw new ArgumentException("扫描处理方式无效。",nameof(request));
        var execution=ScanExecutionContract.Copy(request.Execution);
        var scope=request.ResultScope is null?null:ResultScopeContract.CopyReference(request.ResultScope);
        if(scope is not null && (request.Roots is null || request.Roots.Length!=0)) throw InvalidScope();
        if (request.SelectedRules is null) return request with { Execution=execution,ResultScope=scope };
        var rules = request.SelectedRules.Select(rule =>
        {
            if (rule is null) return null!;
            var executable = rule.ForExecution();
            return HasNameRuleFields(executable) ? CopyNameRule(executable, false) : executable;
        }).ToArray();
        return request with { Execution=execution,ResultScope=scope,SelectedRules=rules };
    }
    private void CachePage(string key,ResultPage page)
    {
        const long maximumBytes=8*1024*1024;
        long bytes=2L*JsonSerializer.SerializeToUtf8Bytes(page,Protocol.Json).Length+256L*page.Items.Length+2L*key.Length;
        if(bytes>maximumBytes) return;
        while(pageKeys.Count>=16 ||cachedPageBytes+bytes>maximumBytes)
        {
            var old=pageKeys.Dequeue();filteredPages.Remove(old.Key);cachedPageBytes-=old.Bytes;
        }
        filteredPages.Add(key,CopyPage(page));
        pageKeys.Enqueue((key,bytes));cachedPageBytes+=bytes;
    }
    private bool TryRefinePage(ResultPage parent,string filter,CancellationToken token,out ResultPage refined)
    {
        refined=parent;
        var sequences=parent.Items.Select(item=>item.Sequence).ToArray();
        if(sequences.Any(sequence=>sequence<=0) || sequences.Distinct().Count()!=sequences.Length)return false;
        var parameters=new List<(string,object?)>{("$filter",filter)};
        var names=sequences.Select((sequence,index)=>{string name="$sequence"+index;parameters.Add((name,sequence));return name;}).ToArray();
        var matching=new HashSet<long>();
        var seen=new HashSet<long>();
        using(var cmd=QueryCommand("SELECT Seq,instr(PathSearch,$filter) FROM CheckRecord WHERE Seq IN("+string.Join(',',names)+")",parameters.ToArray()))
        using(var reader=cmd.ExecuteReader())
            while(reader.Read())
            {
                token.ThrowIfCancellationRequested();
                long sequence=reader.GetInt64(0);seen.Add(sequence);
                if(reader.GetInt64(1)>0)matching.Add(sequence);
            }
        if(seen.Count!=sequences.Length)return false;
        var items=parent.Items.Where(item=>matching.Contains(item.Sequence)).ToArray();
        refined=parent with{Items=items,Total=items.Length};
        return true;
    }
    private static bool IsIssue(MatchStatus match,ReadCoverage coverage,string? reason)=>
        coverage!=ReadCoverage.Excluded && (match==MatchStatus.Undetermined ||coverage is not (ReadCoverage.Complete or ReadCoverage.Deferred) ||!string.IsNullOrWhiteSpace(reason));
    private static string? NormalizeReason(string? reason) => string.IsNullOrWhiteSpace(reason) ? null : reason.Replace('\0','\uFFFD').Trim();
    private static void ValidateId(string id)
    {
        if(string.IsNullOrWhiteSpace(id)||id.Length>256) throw new ArgumentException("标识不能为空或超过256个字符。");
    }
    private SqliteCommand QueryCommand(string sql,params (string Name,object? Value)[] parameters)
    {
        var cmd=queryConnection.CreateCommand();cmd.CommandText=sql;
        foreach(var p in parameters)cmd.Parameters.AddWithValue(p.Name,p.Value??DBNull.Value);
        return cmd;
    }
    private long QueryCount(string where,List<(string,object?)> parameters,string? selectiveIndex)
    {
        var hint=selectiveIndex ?? "INDEXED BY ix_check_path";
        using var cmd=QueryCommand("SELECT count(*) FROM CheckRecord c "+hint+" WHERE "+where,parameters.ToArray());
        return Convert.ToInt64(cmd.ExecuteScalar(),CultureInfo.InvariantCulture);
    }
    private SqliteCommand Command(string sql,SqliteTransaction? tx=null,params (string Name,object? Value)[] parameters)
    {
        var cmd=connection.CreateCommand();cmd.CommandText=sql;cmd.Transaction=tx;
        foreach(var p in parameters) cmd.Parameters.AddWithValue(p.Name,p.Value??DBNull.Value);
        return cmd;
    }
    private object Scalar(string sql,SqliteTransaction? tx=null,params (string Name,object? Value)[] parameters)
    {
        using var cmd=Command(sql,tx,parameters);return cmd.ExecuteScalar()??throw new InvalidOperationException("任务库记录缺失。");
    }
    private int Execute(string sql,SqliteTransaction? tx=null,params (string Name,object? Value)[] parameters)
    {
        using var cmd=Command(sql,tx,parameters);return cmd.ExecuteNonQuery();
    }
    private void Ready()=>ObjectDisposedException.ThrowIf(disposed || scopeCleanupClosing,this);
    private void ReadyWrite()
    {
        Ready();
        if(recoveryWriterFailure is { } error)
            throw new IOException("上次存储操作未能可靠结束，暂时不能写入；已有记录仍可查看。",error);
    }
    public void Dispose()
    {
        lock(scopeDisposeGate) DisposeCore();
    }
    private void DisposeCore()
    {
        Task cleanup;
        lock(gate)
        {
            if(disposed)return;
            scopeCleanupClosing=true;
            cleanup=scopeCleanupTask;
        }
        // The worker needs the writer gate to finish; never wait while either connection gate is held.
        scopeCleanupStopping.Cancel();
        Exception? cleanupError=null;
        try { cleanup.GetAwaiter().GetResult(); }
        catch(Exception error) { cleanupError=error; }
        queryGate.Wait();
        try
        {
            StopPathProjection();
            lock(gate)
            {
                if(disposed)return;disposed=true;queryConnection.Dispose();connection.Dispose();
                totals.Clear();totalKeys.Clear();filteredPages.Clear();pageKeys.Clear();cachedPageBytes=0;pathPreview=null;
                boundaryCounts.Clear();boundaryKeys.Clear();
            }
        }
        finally { queryGate.Release(); }
        scopeCleanupStopping.Dispose();
        if(cleanupError is not null) throw new IOException("未采用的结果范围未能完成清理，原任务记录已保留。",cleanupError);
    }
}

