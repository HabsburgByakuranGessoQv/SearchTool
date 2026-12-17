using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Win32.SafeHandles;
using Search.Infrastructure.Files;

namespace Search.Infrastructure.Persistence;

public sealed partial class SqliteResultStore
{
    private void BackupBeforeMigration(string dataDirectory,int appId,long schemaVersion)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("迁移备份需要 Windows 本机磁盘。");
        // The caller holds a writer transaction; a separate read connection sees only committed source pages.
        var directory=LocalSourcePathPolicy.Validate(dataDirectory);
        var backupDirectory=Path.Combine(directory,"migration-backup-"+Guid.NewGuid().ToString("N"));
        // The validated local data directory is ordinary DOS spelling. Only internally
        // constructed backup paths use the extended Windows spelling; it is never
        // accepted from an untrusted path or used to bypass ancestor validation.
        if (!CreateDirectoryW(@"\\?\"+backupDirectory,IntPtr.Zero))
            throw new IOException("无法安全创建迁移备份目录。",Marshal.GetHRForLastWin32Error());
        LocalSourcePathPolicy.Validate(backupDirectory);
        var backupPath=Path.Combine(backupDirectory,"results.sqlite");
        using var reservation=new FileStream(backupPath,FileMode.CreateNew,FileAccess.ReadWrite,FileShare.ReadWrite);
        var identity=FileIdentity(reservation.SafeFileHandle);
        var readerOptions=new SqliteConnectionStringBuilder(connection.ConnectionString)
        {Mode=SqliteOpenMode.ReadOnly,Cache=SqliteCacheMode.Private,Pooling=false};
        var destinationOptions=new SqliteConnectionStringBuilder
        {DataSource=backupPath,Mode=SqliteOpenMode.ReadWrite,Cache=SqliteCacheMode.Private,Pooling=false,DefaultTimeout=2};
        // The randomly named backup plus its journal may cross MAX_PATH even when
        // the original live database fits. Use the pinned SQLite's normal locking
        // long-path VFS, not the no-lock variant or a user-controlled URI.
        if (backupPath.Length+"-journal".Length>=260)
        {
            destinationOptions.Vfs="win32-longpath";
            destinationOptions.DataSource=@"\\?\"+backupPath;
        }
        using (var source=new SqliteConnection(readerOptions.ConnectionString))
        using (var destination=new SqliteConnection(destinationOptions.ConnectionString))
        {
            source.Open(); destination.Open();
            source.BackupDatabase(destination);
            using var journal=destination.CreateCommand();
            journal.CommandText="PRAGMA journal_mode=DELETE;";
            if (!string.Equals(Convert.ToString(journal.ExecuteScalar(),CultureInfo.InvariantCulture),"delete",StringComparison.OrdinalIgnoreCase))
                throw new IOException("迁移备份的保存方式无法确认。");
        }
        if (File.Exists(backupPath+"-wal") || File.Exists(backupPath+"-journal"))
            throw new IOException("迁移备份有未确认的附属文件。");
        using (var verify=new SqliteConnection(new SqliteConnectionStringBuilder(destinationOptions.ConnectionString)
            {Mode=SqliteOpenMode.ReadOnly}.ConnectionString))
        {
            verify.Open();
            if (BackupScalar(verify,"PRAGMA application_id;")!=appId || BackupScalar(verify,"PRAGMA user_version;")!=schemaVersion)
                throw new InvalidDataException("迁移备份的来源信息不一致。");
            using var quick=verify.CreateCommand();
            quick.CommandText="PRAGMA quick_check;";
            if (!string.Equals(Convert.ToString(quick.ExecuteScalar(),CultureInfo.InvariantCulture),"ok",StringComparison.Ordinal))
                throw new InvalidDataException("迁移备份校验未通过。");
        }
        using (var pathHandle=new FileStream(backupPath,FileMode.Open,FileAccess.Read,FileShare.ReadWrite))
            if (FileIdentity(pathHandle.SafeFileHandle)!=identity)
                throw new IOException("迁移备份文件已发生变化。");
        reservation.Flush(flushToDisk:true);
        reservation.Position=0;
        var hash=Convert.ToHexString(SHA256.HashData(reservation));
        var marker=JsonSerializer.SerializeToUtf8Bytes(new { applicationId=appId,version=schemaVersion,sha256=hash });
        using var completed=new FileStream(Path.Combine(backupDirectory,"completed.json"),FileMode.CreateNew,FileAccess.Write,FileShare.Read);
        completed.Write(marker);
        completed.Flush(flushToDisk:true);
    }

    private static long BackupScalar(SqliteConnection connection,string sql)
    {
        using var command=connection.CreateCommand(); command.CommandText=sql;
        return Convert.ToInt64(command.ExecuteScalar(),CultureInfo.InvariantCulture);
    }

    private static (uint Volume,uint High,uint Low) FileIdentity(SafeFileHandle handle)
    {
        if (!GetFileInformationByHandle(handle,out var info)) throw new IOException("无法确认迁移备份文件身份。",Marshal.GetHRForLastWin32Error());
        if ((info.High|info.Low)==0 || (info.High&info.Low)==uint.MaxValue || info.Links!=1 || (info.Attributes&0x410)!=0)
            throw new IOException("迁移备份文件身份不可用。");
        return (info.Volume,info.High,info.Low);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HandleInfo
    {
        public uint Attributes; public System.Runtime.InteropServices.ComTypes.FILETIME Created,Accessed,Modified;
        public uint Volume,SizeHigh,SizeLow,Links,High,Low;
    }
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true,ExactSpelling=true)]
    [return:MarshalAs(UnmanagedType.Bool)] private static extern bool CreateDirectoryW(string path,IntPtr attributes);
    [DllImport("kernel32.dll",SetLastError=true)]
    [return:MarshalAs(UnmanagedType.Bool)] private static extern bool GetFileInformationByHandle(SafeFileHandle handle,out HandleInfo info);
}
