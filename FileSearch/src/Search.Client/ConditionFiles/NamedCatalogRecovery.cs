using System.Collections.ObjectModel;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using Search.Client;

namespace Search.Client.ConditionFiles;

internal sealed record CatalogRecoveryEntry(string Name, long Length, string Hash);
internal sealed record CatalogRecoveryResult<T>(T Snapshot, string BackupDirectory);
internal sealed class CatalogRecoveryInspection
{
    internal CatalogRecoveryInspection(string directory, string name, IEnumerable<CatalogRecoveryEntry> files)
    { DirectoryPath = directory; FileName = name; Files = Array.AsReadOnly(files.ToArray()); }
    internal string DirectoryPath { get; }
    internal string FileName { get; }
    internal ReadOnlyCollection<CatalogRecoveryEntry> Files { get; }
}

// Only the two optional named catalogs use this recovery. No database, general settings,
// or source file can be selected. Owners hold their ordinary writer lock while publishing.
internal static class NamedCatalogRecovery
{
    internal const string FileTypeGroupsName = "file-type-groups.json";
    internal const int MaximumFiles = 32;
    internal const int MaximumFileBytes = 4 * 1024 * 1024;
    internal const long MaximumTotalBytes = 16L * 1024 * 1024;

    internal static CatalogRecoveryInspection Inspect(string directory, string fileName) =>
        Capture(directory, fileName, null);

    private static CatalogRecoveryInspection Capture(string directory, string fileName, string? ignoredOwned)
    {
        if (fileName != PersistentLocationFiltersFile.FileName && fileName != FileTypeGroupsName)
            throw new ArgumentException("仅允许恢复公共位置过滤组或自定义类型组。");
        directory = LocalPath.Validate(Path.GetFullPath(directory));
        var paths = new List<string> { Path.Combine(directory, fileName) };
        try
        {
            foreach (var path in Directory.EnumerateFiles(directory, fileName + ".*.tmp"))
            {
                if (string.Equals(path, ignoredOwned, StringComparison.Ordinal)) continue;
                if (paths.Count >= MaximumFiles + 1) throw new IOException("待核对文件过多，原文件保留，未恢复。");
                paths.Add(path);
            }
        }
        catch (DirectoryNotFoundException) { }
        var entries = new List<CatalogRecoveryEntry>(); long total = 0;
        foreach (var path in paths.Order(StringComparer.Ordinal))
        {
            byte[] bytes;
            try { bytes = Read(path); }
            catch (FileNotFoundException) { if (path == paths[0]) continue; throw; }
            catch (DirectoryNotFoundException) { if (path == paths[0] && paths.Count == 1) continue; throw; }
            if (entries.Count >= MaximumFiles || bytes.Length > MaximumTotalBytes - total)
                throw new IOException("待核对文件超过恢复预算，原文件保留，未恢复。");
            total += bytes.Length;
            entries.Add(new(Path.GetFileName(path), bytes.LongLength, Convert.ToHexString(SHA256.HashData(bytes))));
        }
        return new(directory, fileName, entries);
    }

    internal static string PublishEmpty(CatalogRecoveryInspection expected, string directory, string fileName,
        byte[] replacement, Action? beforePublish = null)
    {
        ArgumentNullException.ThrowIfNull(expected); ArgumentNullException.ThrowIfNull(replacement);
        if (replacement.Length is <= 0 or > 256 * 1024) throw new ArgumentException("恢复设置无效。");
        var actual = Inspect(directory, fileName);
        Confirm(expected, actual);
        if (actual.Files.Count == 0) throw new IOException("没有需要保留的设置文件，请重新读取。");
        var backup = LocalPath.Validate(Path.Combine(actual.DirectoryPath,
            fileName + ".recovery-" + Guid.NewGuid().ToString("N")));
        if (Directory.Exists(backup) || File.Exists(backup)) throw new IOException("恢复副本位置已被占用。");
        Directory.CreateDirectory(backup);
        // Retain all backups even when a later stage fails. No unrelated or abandoned
        // staging file is moved, renamed, deleted, or interpreted as a valid catalog.
        foreach (var entry in actual.Files)
        {
            var bytes = Read(Path.Combine(actual.DirectoryPath, entry.Name));
            if (bytes.LongLength != entry.Length || Convert.ToHexString(SHA256.HashData(bytes)) != entry.Hash)
                throw Changed();
            var copyPath = LocalPath.Validate(Path.Combine(backup, entry.Name));
            using (var output = new FileStream(copyPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            { output.Write(bytes); output.Flush(flushToDisk: true); }
            if (Convert.ToHexString(SHA256.HashData(Read(copyPath))) != entry.Hash)
                throw new IOException("恢复副本内容无法确认，尚未替换设置。副本：" + backup);
        }
        var receipt = JsonSerializer.SerializeToUtf8Bytes(new { format = 1, catalog = fileName,
            captured = DateTimeOffset.UtcNow, files = actual.Files, purpose = "Preserved before explicit empty-catalog recovery" });
        using (var output = new FileStream(LocalPath.Validate(Path.Combine(backup, "recovery.json")),
            FileMode.CreateNew, FileAccess.Write, FileShare.None))
        { output.Write(receipt); output.Flush(flushToDisk: true); }

        var target = LocalPath.Validate(Path.Combine(actual.DirectoryPath, fileName));
        var staging = LocalPath.Validate(target + "." + Guid.NewGuid().ToString("N") + ".tmp");
        OwnedTemporaryFile? owned = null; var published = false;
        try
        {
            owned = OwnedTemporaryFile.Create(staging);
            using (var output = owned.OpenWrite()) { output.Write(replacement); output.Flush(flushToDisk: true); }
            beforePublish?.Invoke();
            Confirm(actual, Capture(actual.DirectoryPath, fileName, staging));
            owned.Rename(LocalPath.Validate(target), replace: actual.Files.Any(file => file.Name == fileName));
            published = true; owned.Dispose(); owned = null;
            return backup;
        }
        catch (Exception error)
        {
            error.Data["NamedCatalogRecovery.BackupDirectory"] = backup;
            if (published) throw new IOException("空设置已发布，但关闭状态未确认。请先重新读取，不要重复恢复。副本：" + backup, error);
            if (owned is not null)
                try { owned.Delete(); }
                catch (Exception cleanup) when (cleanup is not OutOfMemoryException) { error.Data["NamedCatalogRecovery.Cleanup"] = cleanup; }
            throw;
        }
        finally { owned?.Dispose(); }
    }

    private static byte[] Read(string path)
    {
        path = LocalPath.Validate(path);
        var attributes = File.GetAttributes(path);
        if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Offline | FileAttributes.Directory)) != 0)
            throw new IOException("设置文件是链接、未完整保存在本机或是目录，保留原位置，不能自动恢复。");
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (input.Length > MaximumFileBytes) throw new IOException("设置文件过大，保留原文件，不能自动恢复。");
        var bytes = new byte[checked((int)input.Length)]; input.ReadExactly(bytes);
        if (input.ReadByte() != -1) throw Changed();
        return bytes;
    }
    private static void Confirm(CatalogRecoveryInspection expected, CatalogRecoveryInspection actual)
    {
        if (expected.DirectoryPath != actual.DirectoryPath || expected.FileName != actual.FileName ||
            !expected.Files.SequenceEqual(actual.Files)) throw Changed();
    }
    private static IOException Changed() => new("设置或待确认文件已变化，未恢复。请重新检查并确认。");
}
