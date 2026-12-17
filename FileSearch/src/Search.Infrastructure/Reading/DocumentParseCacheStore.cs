using System.ComponentModel;
using System.Security.Cryptography;
using System.Text;
using Search.Infrastructure.Runtime;

namespace Search.Infrastructure.Reading;

internal sealed record DocumentParseDiskStatus(int Entries, long Bytes, long Capacity);

// Optional cache storage only. This class never opens a source document, a
// result database, a session file or another module's directory. Callers still
// need a freshly verified source key and a current publication generation.
internal sealed class DocumentParseCacheStore : IDocumentParseCacheStorage
{
    internal const long MaximumCapacity = 256L * 1024 * 1024;
    private const int MaximumExpiryChecksPerWrite = 2;
    private readonly string dataDirectory;
    private readonly long capacity;
    private readonly int maximumEntries;
    private readonly TimeProvider clock;
    private readonly TimeSpan lifetime;

    internal DocumentParseCacheStore(string dataDirectory, long capacity = 64L * 1024 * 1024, int maximumEntries = 32,
        TimeSpan? lifetime = null, TimeProvider? clock = null)
    {
        if (string.IsNullOrWhiteSpace(dataDirectory) || capacity is < 1 or > MaximumCapacity || maximumEntries is < 1 or > 32 ||
            lifetime is { } age && (age <= TimeSpan.Zero || age > DocumentParseCacheRecord.MaximumLifetime))
            throw new ArgumentException("解析缓存存储配置无效。");
        this.dataDirectory = dataDirectory; this.capacity = capacity; this.maximumEntries = maximumEntries;
        this.lifetime = lifetime ?? TimeSpan.FromDays(1); this.clock = clock ?? TimeProvider.System;
    }

    public async Task<ParsedDocument?> ReadAsync(DocumentParseKey key, CancellationToken token)
    {
        var id = FileId(key);
        token.ThrowIfCancellationRequested();
        try
        {
            using var directory = new DocumentParseCacheDirectory(dataDirectory, create: false);
            using var input = directory.OpenRead(id);
            var bytes = await ReadCiphertextAsync(input, token).ConfigureAwait(false);
            try { return DocumentParseCacheProtection.Unprotect(bytes, key, clock.GetUtcNow(), token); }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    public async Task<bool> WriteAsync(DocumentParseKey key, ParsedDocument value, CancellationToken token)
    {
        var id = FileId(key);
        var now = clock.GetUtcNow();
        var bytes = DocumentParseCacheProtection.Protect(key, value, now, now + lifetime, token);
        try
        {
            if (bytes.Length > capacity) return false;
            token.ThrowIfCancellationRequested();
            using var directory = new DocumentParseCacheDirectory(dataDirectory, create: true);
            using var publication = directory.LockPublication();
            var entries = ReadEntries(directory, token).ToList();
            var existing = entries.SingleOrDefault(entry => entry.Id == id);
            if (existing is not null)
            {
                using var input = directory.OpenRead(id, existing.Stamp);
                var current = ReadAuthenticated(input, id, token);
                if (current.Key != key) throw Invalid();
                if (current.Expires > now) return false;
            }
            if (existing is not null)
            {
                RemoveAuthenticated(directory, existing, token);
                entries.Remove(existing);
            }
            long used = entries.Sum(entry => entry.Stamp.Bytes);
            var expiryChecks = 0;
            var oldestFreshWrite = (now - DateTimeOffset.FromFileTime(0) - lifetime).Ticks;
            foreach (var victim in entries.OrderBy(entry => entry.Stamp.Modified).ThenBy(entry => entry.Id, StringComparer.Ordinal).ToArray())
            {
                if (entries.Count < maximumEntries && used <= capacity - bytes.Length)
                {
                    // The file timestamp only selects candidates. The protected expiry decides removal.
                    if (victim.Stamp.Modified > oldestFreshWrite || expiryChecks >= MaximumExpiryChecksPerWrite) break;
                    expiryChecks++;
                    if (!TryRemoveExpired(directory, victim, now, token)) continue;
                }
                else RemoveAuthenticated(directory, victim, token);
                entries.Remove(victim); used -= victim.Stamp.Bytes;
            }
            if (entries.Count >= maximumEntries || used > capacity - bytes.Length) return false;
            token.ThrowIfCancellationRequested();
            using var pending = directory.Create(id);
            try
            {
                await pending.Stream.WriteAsync(bytes, token).ConfigureAwait(false);
                await pending.Stream.FlushAsync(token).ConfigureAwait(false);
                pending.Stream.Flush(flushToDisk: true);
                token.ThrowIfCancellationRequested();
                pending.Publish(directory.Root, id);
                return true;
            }
            catch (Exception error)
            {
                try { pending.Discard(); }
                catch (Exception cleanup) { ReaderFaultPolicy.ThrowReadCleanupFailure(error, cleanup, token); throw; }
                throw;
            }
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    public int Clear(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var directory = OpenExisting();
        if (directory is null) return 0;
        using var publication = directory.LockPublication();
        var entries = ReadEntries(directory, token);
        // Reject unknown/corrupt content before starting the ordinary clear.
        // Removal reauthenticates under its exclusive original handle.
        foreach (var entry in entries)
        {
            using var input = directory.OpenRead(entry.Id, entry.Stamp);
            _ = ReadAuthenticated(input, entry.Id, token);
        }
        var removed = 0;
        foreach (var entry in entries) { RemoveAuthenticated(directory, entry, token); removed++; }
        return removed;
    }

    public DocumentParseDiskStatus ReadStatus(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var directory = OpenExisting();
        if (directory is null) return new(0, 0, capacity);
        var entries = ReadEntries(directory, token);
        return new(entries.Length, entries.Sum(entry => entry.Stamp.Bytes), capacity);
    }

    private DocumentParseCacheDirectory? OpenExisting()
    {
        try { return new(dataDirectory, create: false); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    internal static string FileId(DocumentParseKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (!key.Valid) throw new ArgumentException("解析缓存键无效。");
        var bytes = Encoding.ASCII.GetBytes("2:" + key.SourceSha256 + ":" + key.Extension + ":" + key.AssetSha256 +
            ":" + key.EnvironmentSha256 + ":" + key.Profile.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return Convert.ToHexString(SHA256.HashData(bytes));
    }

    private static Entry[] ReadEntries(DocumentParseCacheDirectory directory, CancellationToken token)
    {
        var entries = new List<Entry>();
        foreach (var id in directory.ListIds())
        {
            token.ThrowIfCancellationRequested();
            using var input = directory.OpenRead(id);
            var stamp = DocumentParseCacheDirectory.Stamp(input.SafeFileHandle);
            if (stamp.Bytes is < 1 or > DocumentParseCacheProtection.MaximumBytes) throw Invalid();
            entries.Add(new(id, stamp));
        }
        return entries.ToArray();
    }

    private static void RemoveAuthenticated(DocumentParseCacheDirectory directory, Entry entry, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!directory.Remove(entry.Id, entry.Stamp, input =>
            { _ = ReadAuthenticated(input, entry.Id, token); return true; })) throw Invalid();
    }

    private static bool TryRemoveExpired(DocumentParseCacheDirectory directory, Entry entry, DateTimeOffset now, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            return directory.Remove(entry.Id, entry.Stamp, input => ReadAuthenticated(input, entry.Id, token).Expires <= now);
        }
        catch (InvalidDataException) { return false; }
        catch (IOException error) when (error.InnerException is Win32Exception { NativeErrorCode: 32 or 33 }) { return false; }
    }

    private static StoredDocumentParse ReadAuthenticated(FileStream input, string id, CancellationToken token)
    {
        if (input.Length is < 1 or > DocumentParseCacheProtection.MaximumBytes) throw Invalid();
        var bytes = new byte[checked((int)input.Length)];
        try
        {
            var offset = 0;
            while (offset < bytes.Length)
            {
                token.ThrowIfCancellationRequested();
                var read = input.Read(bytes, offset, Math.Min(65536, bytes.Length - offset));
                if (read == 0) throw Invalid();
                offset += read;
            }
            var record = DocumentParseCacheProtection.Inspect(bytes, token);
            if (FileId(record.Key) != id) throw Invalid();
            return record;
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private static async Task<byte[]> ReadCiphertextAsync(FileStream input, CancellationToken token)
    {
        if (input.Length is < 1 or > DocumentParseCacheProtection.MaximumBytes) throw Invalid();
        var bytes = new byte[checked((int)input.Length)];
        try { await input.ReadExactlyAsync(bytes, token).ConfigureAwait(false); return bytes; }
        catch { CryptographicOperations.ZeroMemory(bytes); throw; }
    }
    private static InvalidDataException Invalid() => new("解析缓存内容无法确认，已有文件已保留。");
    private sealed record Entry(string Id, DocumentParseCacheFileStamp Stamp);
}

