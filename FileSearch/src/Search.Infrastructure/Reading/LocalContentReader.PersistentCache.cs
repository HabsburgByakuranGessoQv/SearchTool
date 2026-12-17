using Search.Contracts;
using ReaderAssetCachePrototype;

namespace Search.Infrastructure.Reading;

public sealed partial class LocalContentReader
{
    internal DocumentParseCachePersistence? PersistentParseCache { get; private set; }
    private readonly SemaphoreSlim parseCacheControls = new(1);
    private Task<bool>? parseCacheCloseAttempt;

    private void InitializePersistentParseCache(DocumentParseCachePreference preference)
    {
        if (readerDataDirectory is null) return;
        try
        {
            PersistentParseCache = new(new DocumentParseCacheStore(readerDataDirectory),
                initiallyEnabled: preference.Enabled == true && preference.PersistenceEnabled == true &&
                    Volatile.Read(ref parseCacheUnavailable) == 0);
        }
        catch (Exception error) { CheckReadFailure(error); PersistentParseCache = null; }
    }

    private DocumentParseCachePersistence RequirePersistentParseCache()
    {
        lock (readerSessionGate)
        {
            RequireOpenParseCacheControl();
            if (readerDataDirectory is null) throw new IOException("未配置持久缓存位置。");
            return PersistentParseCache ??= new(new DocumentParseCacheStore(readerDataDirectory));
        }
    }

    private async Task<DocumentParseCacheProbe?> ReadParseCacheAsync(DocumentParseKey? key, CancellationToken token)
    {
        var probe = ReadParseCache(key);
        if (key is null || probe is null || probe.Value is not null || PersistentParseCache is not { } persistent) return probe;
        var disk = await persistent.ReadAsync(key, token).ConfigureAwait(false);
        var value = disk.Value is not null && key.Accepts(disk.Value) && ParseCacheEnvironmentMatches(key) ? disk.Value : null;
        return probe with { Value = value, PersistentGeneration = disk.Generation, FromPersistence = value is not null };
    }

    private async Task<(DocumentParseKey? Key, DocumentParseCacheProbe? Probe)> ReadParseCacheBeforeStagingAsync(
        OwnedStaging.ReaderResourceSession? session, string sourceHash, string extension, bool rawParts, CancellationToken token)
    {
        if (session is null || Volatile.Read(ref parseCacheUnavailable) != 0 || PersistentParseCache is not { CanRead: true } persistent)
            return default;

        using var ready = session.TryBorrowJavaCacheProof(token);
        if (ready is not null)
        {
            var readyKey = ParseCacheKey(sourceHash, extension, ready.SourceManifestSha256, rawParts);
            return (readyKey, await ReadParseCacheAsync(readyKey, token).ConfigureAwait(false));
        }

        // The manifest digest only selects a record. The checked source lease authorizes using its data.
        var closed = false;
        string digest;
        try { digest = ReaderAssetCache.CurrentManifestDigest(assets, () => closed = true); }
        catch (Exception error) when (closed && IsOptionalCacheSourceFailure(error)) { return default; }
        var key = ParseCacheKey(sourceHash, extension, digest, rawParts);
        if (key is null || (await persistent.ReadAsync(key, token).ConfigureAwait(false)).Value is null) return default;
        try
        {
            using var verified = await session.BorrowJavaCacheProofAsync(token).ConfigureAwait(false);
            if (verified.SourceManifestSha256 != key.AssetSha256) return default;
            // Re-read after verification so preference or clear operations take effect.
            return (key, await ReadParseCacheAsync(key, token).ConfigureAwait(false));
        }
        catch (Exception error) when (IsOptionalCacheSourceFailure(error)) { return default; }
    }

    private static bool IsOptionalCacheSourceFailure(Exception error) =>
        (error is IOException or UnauthorizedAccessException or InvalidDataException or System.ComponentModel.Win32Exception or
            System.Text.Json.JsonException or FormatException or InvalidOperationException) &&
        !error.Data.Contains("ReaderAssetCleanupFailure") && ReaderAssetFaultPolicy.IsKnownNonFatal(error);

    public async Task<DocumentParseCacheState> ReadDocumentParseCacheStateAsync(CancellationToken token)
    {
        await parseCacheControls.WaitAsync(token).ConfigureAwait(false);
        try { return await ReadCombinedParseCacheStateAsync(token).ConfigureAwait(false); }
        finally { parseCacheControls.Release(); }
    }

    public async Task<DocumentParseCacheState> ApplyDocumentParseCachePreferenceAsync(bool expected, bool persistence, CancellationToken token)
    {
        await parseCacheControls.WaitAsync(token).ConfigureAwait(false);
        try
        {
            RequireOpenParseCacheControl();
            var preference = DocumentParseCachePreference.Read(readerDataDirectory);
            if (preference.Enabled is not { } enabled || preference.PersistenceEnabled is not { } keep)
                throw new IOException(preference.Notice ?? "本机缓存设置无法读取。");
            if ((persistence ? keep : enabled) != expected)
                throw new InvalidOperationException("缓存设置已变化，请刷新后再操作。");
            SetDocumentParseCacheEnabled(enabled);
            await RequirePersistentParseCache().ConfigureAsync(enabled && keep, token).ConfigureAwait(false);
            return await ReadCombinedParseCacheStateAsync(token).ConfigureAwait(false);
        }
        finally { parseCacheControls.Release(); }
    }

    public async Task<DocumentParseCacheState> ClearDocumentParseCacheWithStateAsync(CancellationToken token)
    {
        await parseCacheControls.WaitAsync(token).ConfigureAwait(false);
        try
        {
            RequireOpenParseCacheControl();
            ClearDocumentParseCache();
            if (readerDataDirectory is not null)
                await RequirePersistentParseCache().ClearAsync(token).ConfigureAwait(false);
            return await ReadCombinedParseCacheStateAsync(token).ConfigureAwait(false);
        }
        finally { parseCacheControls.Release(); }
    }

    private async Task<DocumentParseCacheState> ReadCombinedParseCacheStateAsync(CancellationToken token)
    {
        var preference = DocumentParseCachePreference.Read(readerDataDirectory);
        var persisted = PersistentParseCache is { } cache ? await cache.ReadStateAsync(token).ConfigureAwait(false) : null;
        var memory = ReadDocumentParseCacheState(preference);
        if (readerDataDirectory is null) return memory;
        var available = persisted is { Available: true, Storage: not null };
        var notice = preference.Notice;
        if (persisted?.Notice is { } issue) notice = notice is null ? issue : notice + " " + issue;
        if (!available && notice is null) notice = "持久缓存状态暂时无法确认，可刷新核对；普通读取仍可使用。";
        var state = memory with
        {
            Persistence = new DocumentParsePersistenceView(memory.Enabled && available && persisted!.Enabled,
                persisted?.Enabled ?? false, preference.PersistenceEnabled, available, available ? persisted!.Storage!.Entries : null,
                available ? persisted!.Storage!.Bytes : null,
                persisted?.Storage?.Capacity ?? DocumentParseCacheContract.DefaultDiskBytes, notice)
        };
        DocumentParseCacheContract.Validate(state);
        return state;
    }

    private void RequireOpenParseCacheControl()
    {
        lock (readerSessionGate)
            if (readerClosing) throw new IOException("读取组件正在关闭，缓存控制未执行。");
    }

    private async Task<bool> CloseReaderWithParseCacheAsync()
    {
        // Cancel held disk operations before waiting for a control request that
        // may itself be waiting for the disk. Closing admission is already set.
        var persistentClose = PersistentParseCache?.CloseAsync() ?? Task.CompletedTask;
        await parseCacheControls.WaitAsync().ConfigureAwait(false);
        try
        {
            Exception? failure = null;
            try { await persistentClose.ConfigureAwait(false); }
            catch (Exception error) { failure = error; }
            try { ClearParseCacheAfterDrained(); }
            catch (Exception error) { failure = failure is null ? error : new AggregateException(failure, error); }
            var released = false;
            try
            {
                Task<bool> resources;
                lock (readerSessionGate) resources = readerSession?.BeginCloseAfterDrained() ?? Task.FromResult(true);
                released = await resources.ConfigureAwait(false);
            }
            catch (Exception error) { failure = failure is null ? error : new AggregateException(failure, error); }
            if (failure is not null)
            {
                CheckReadFailure(failure);
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
            }
            return released;
        }
        finally { parseCacheControls.Release(); }
    }
}

