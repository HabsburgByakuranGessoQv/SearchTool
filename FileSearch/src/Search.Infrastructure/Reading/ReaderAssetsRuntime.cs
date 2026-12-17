using ReaderAssetCachePrototype;
using Search.Infrastructure.Files;
using Search.Infrastructure.Runtime;
using SharedLeaseDraft;

namespace Search.Infrastructure.Reading;

internal sealed class ReaderAssetInvalidException(Exception inner)
    : IOException("读取组件校验未通过，文件未检查。", inner);

// The owning Host must close only after the reader workers have stopped.
[System.Runtime.Versioning.SupportedOSPlatform("windows")]
internal sealed class ReaderAssetsRuntime
{
    private ReaderAssetCache? cache;
    private readonly SharedReaderLease java, managed, nativeText, full, javaCacheSource;
    private readonly SemaphoreSlim preparationGate = new(1);
    private readonly Dictionary<ReaderAssetPurpose, object> owners =
        Enum.GetValues<ReaderAssetPurpose>().ToDictionary(purpose => purpose, _ => new object());
    private bool fullIsTemporary;

    internal ReaderAssetsRuntime(string assetSource, string cacheDirectory, OwnedStaging session,
        Func<ReaderAssetPurpose, CancellationToken, Task<IReaderAssetLease?>>? alternate = null)
    {
        ArgumentNullException.ThrowIfNull(assetSource);
        ArgumentNullException.ThrowIfNull(cacheDirectory);
        ArgumentNullException.ThrowIfNull(session);
        // No filesystem access or asset validation until a document actually needs it.
        java = new SharedReaderLease(token => CreateLeaseAsync(ReaderAssetPurpose.Java, token));
        managed = new SharedReaderLease(token => CreateLeaseAsync(ReaderAssetPurpose.TextWorker, token));
        nativeText = new SharedReaderLease(token => CreateLeaseAsync(ReaderAssetPurpose.NativeTextWorker, token));
        full = new SharedReaderLease(async token =>
            await PrepareAsync(ReaderAssetPurpose.Converter, token).ConfigureAwait(false) ??
            throw new InvalidOperationException("Full reader asset lease was not prepared."));
        javaCacheSource = new SharedReaderLease(async token =>
        {
            await preparationGate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                return new RealAssetAdapter(await CheckedCache().PinJavaCacheSourceAsync(assetSource, token).ConfigureAwait(false));
            }
            finally { preparationGate.Release(); }
        });

        ReaderAssetCache CheckedCache()
        {
            var destination = LocalSourcePathPolicy.Validate(Path.GetFullPath(cacheDirectory));
            var prepared = cache ??= new ReaderAssetCache(destination, session);
            prepared.RetryRetainedBusy();
            if (prepared.RetainedCount != 0 || prepared.HasUnconfirmedStage)
                throw new IOException("Reader asset cleanup could not be confirmed.");
            return prepared;
        }

        async Task<IReaderAssetLease> CreateLeaseAsync(ReaderAssetPurpose purpose, CancellationToken token)
        {
            // A managed publication already includes the text-worker role.
            // If that immutable lease is live, use its existing native
            // assets instead of creating an additional -T publication.
            // This must not prepare the managed runtime for a text-only user.
            if (purpose == ReaderAssetPurpose.NativeTextWorker &&
                managed!.TryBorrowReady(token) is { } existing)
            {
                try
                {
                    // Validate the precise native layout before returning the
                    // parent borrow. NativeTextFromVerifiedStage grants no
                    // shared runtime, including when this is a full tree.
                    _ = ReaderWorkerAssets.NativeTextFromVerifiedStage(existing.Path);
                    token.ThrowIfCancellationRequested();
                }
                catch (Exception error)
                {
                    try { existing.Dispose(); }
                    catch (Exception cleanup) { ReaderFaultPolicy.ThrowReadCleanupFailure(error, cleanup, token); }
                    throw;
                }
                return HoldBorrow(existing, token);
            }
            var direct = await PrepareAsync(purpose, token).ConfigureAwait(false);
            return direct ?? HoldBorrow(await full.BorrowAsync(token).ConfigureAwait(false), token);
        }

        async Task<IReaderAssetLease?> PrepareAsync(ReaderAssetPurpose purpose, CancellationToken token)
        {
            // A workspace serializes creation and tracks any unconfirmed cleanup.
            await preparationGate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                var isFull = purpose == ReaderAssetPurpose.Converter;
                if (!isFull && fullIsTemporary) return null;
                var source = LocalSourcePathPolicy.Validate(Path.GetFullPath(assetSource));
                var prepared = CheckedCache();
                try
                {
                    var lease = await prepared.PrepareAsync(source, purpose, token).ConfigureAwait(false);
                    if (isFull) fullIsTemporary = lease.IsTemporary;
                    return new RealAssetAdapter(lease);
                }
                catch (ReaderAssetPurposeFallbackException) when (!isFull)
                {
                    return null;
                }
                catch (Exception error) when ((error is InvalidDataException or OwnedStaging.ReaderWorkspace.ReaderSessionCapacityException) &&
                    !error.Data.Contains("ReaderAssetCleanupFailure") && ReaderAssetFaultPolicy.IsKnownNonFatal(error))
                {
                    var failure = error is InvalidDataException ? new ReaderAssetInvalidException(error) : error;
                    if (alternate is not null && prepared.RetainedCount == 0 && !prepared.HasUnconfirmedStage &&
                        await alternate(purpose, token).ConfigureAwait(false) is { } recovered)
                        return recovered;
                    if (ReferenceEquals(failure, error)) throw;
                    throw failure;
                }
            }
            finally { preparationGate.Release(); }
        }
    }

    // Disposing a borrow does not close or delete the shared assets.
    internal Task<SharedReaderLease.BorrowedLease> BorrowAsync(ReaderAssetPurpose purpose, CancellationToken cancellationToken) =>
        (ReaderAssetLayout.ScopeFor(purpose) switch
        {
            ReaderAssetScope.Java => java,
            ReaderAssetScope.Managed => managed,
            ReaderAssetScope.NativeText => nativeText,
            ReaderAssetScope.Full => full,
            _ => throw new ArgumentOutOfRangeException(nameof(purpose))
        }).BorrowAsync(cancellationToken);

    internal object AssetOwner(ReaderAssetPurpose purpose) => owners[purpose];

    internal SharedReaderLease.BorrowedLease? TryBorrowJavaCacheProof(CancellationToken token) =>
        java.TryBorrowReady(token) ?? javaCacheSource.TryBorrowReady(token);

    internal Task<SharedReaderLease.BorrowedLease> BorrowJavaCacheProofAsync(CancellationToken token) =>
        javaCacheSource.BorrowAsync(token);

    internal async Task<bool> TryCloseAsync()
    {
        // Scoped leases may hold a borrow of the full lease.
        // NativeText can own a borrow of managed. Drain it first, before
        // attempting to release its parent (which may itself borrow full).
        if (!await nativeText.CloseAsync().ConfigureAwait(false)) return false;
        // Temporary stages use the same filesystem lock during cleanup.
        var javaClosed = await java.CloseAsync().ConfigureAwait(false);
        var managedClosed = await managed.CloseAsync().ConfigureAwait(false);
        if (!javaClosed || !managedClosed || !await full.CloseAsync().ConfigureAwait(false)) return false;
        if (!await javaCacheSource.CloseAsync().ConfigureAwait(false)) return false;
        if (cache is not { } prepared) return true;
        prepared.RetryRetainedBusy();
        return prepared.RetainedCount == 0 && !prepared.HasUnresolvedStage;
    }

    internal static IReaderAssetLease HoldBorrow(SharedReaderLease.BorrowedLease borrow, CancellationToken token)
    {
        try { return new BorrowedAssetLease(borrow); }
        catch (Exception error)
        {
            try { borrow.Dispose(); }
            catch (Exception cleanup) { ReaderFaultPolicy.ThrowReadCleanupFailure(error, cleanup, token); }
            throw;
        }
    }

    private sealed class BorrowedAssetLease(SharedReaderLease.BorrowedLease borrow) : IReaderAssetLease
    {
        public string Path => borrow.Path;
        public string? SourceManifestSha256 => borrow.SourceManifestSha256;
        public bool TryRelease() { borrow.Dispose(); return true; }
    }
}
