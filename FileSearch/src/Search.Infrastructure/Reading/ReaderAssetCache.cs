using System.Runtime.InteropServices;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.IO.Compression;
using Search.Infrastructure.WindowsSandbox;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Search.Infrastructure.Files;
using ReaderAssetStageDraft;
using Search.Infrastructure.Reading;

namespace ReaderAssetCachePrototype;

public enum ReaderStageResidue { Unknown, Clear, Pending }

[System.Runtime.Versioning.SupportedOSPlatform("windows")]
public sealed class ReaderAssetCache
{
    private readonly AssetStage stage;
    private readonly AssetStage published;
    private readonly OwnedStaging session;
    private OwnedStaging.OwnedAssetStage? activeStage;
    private sealed record TemporaryStage(OwnedStaging.OwnedAssetStage Owner, long Bytes);
    private readonly ConcurrentDictionary<ReaderAssetScope, TemporaryStage> temporaryStages = new();
    private int temporaryCleanupUncertain;
    internal bool HasUnconfirmedStage => Volatile.Read(ref activeStage)?.Unresolved == true || Volatile.Read(ref temporaryCleanupUncertain) != 0;
    internal bool HasUnresolvedStage => HasUnconfirmedStage || !temporaryStages.IsEmpty;
    internal ReaderAssetCache(string cacheRoot, OwnedStaging session)
    {
        this.session = session ?? throw new ArgumentNullException(nameof(session));
        published = new AssetStage(cacheRoot);
        stage = new AssetStage(session.SessionDirectory);
    }
    private readonly List<AssetLease> retained = [];
    internal int RetainedCount { get { lock (retained) return retained.Count; } }
    internal AssetLease[] Retained { get { lock (retained) return retained.ToArray(); } }
    internal void RetryRetainedBusy()
    {
        lock (retained)
        {
            for (var i = retained.Count - 1; i >= 0; i--)
                if (retained[i].RetryableBusy && retained[i].TryRelease()) retained.RemoveAt(i);
        }
    }
    // This is the most recent observation, not a claim about later filesystem changes.
    private int residue;
    private string? reservedStage;
    private int stageCreated;
    public ReaderStageResidue StageResidue => (ReaderStageResidue)Volatile.Read(ref residue);
    internal string? ReservedStage => Volatile.Read(ref reservedStage);
    internal bool StageCreated => Volatile.Read(ref stageCreated) != 0;

    private bool ObserveStages(string cache)
    {
        Volatile.Write(ref residue, (int)ReaderStageResidue.Unknown);
        // Enumerate names only. Never open, traverse, or remove an unknown entry.
        var names = Directory.EnumerateFileSystemEntries(cache).Where(path =>
            Path.GetFileName(path).StartsWith("stage-", StringComparison.OrdinalIgnoreCase)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Volatile.Write(ref residue, (int)(names.Count != 0 ? ReaderStageResidue.Pending : ReaderStageResidue.Clear));
        return names.SetEquals(temporaryStages.Values.Select(stage => stage.Owner.Path));
    }

    private void ReserveStage(string path)
    {
        Volatile.Write(ref reservedStage, path);
        Volatile.Write(ref stageCreated, 0);
        Volatile.Write(ref residue, (int)ReaderStageResidue.Unknown);
    }

    private void ConfirmStageCreated()
    {
        Volatile.Write(ref stageCreated, 1);
        Volatile.Write(ref residue, (int)ReaderStageResidue.Pending);
    }

    private void ReleaseAfterFailure(AssetLease owner, Exception failure)
    {
        if (owner.TryRelease()) return;
        lock (retained) retained.Add(owner);
        failure.Data["ReaderAssetCleanupFailure"] = owner.ReleaseFailure!;
    }
    private const string ManifestName = "file-manifest.json";
    private const int MaxManifestBytes = 4 * 1024 * 1024;
    private const int MaxEntries = 20000;
    private const long MaxAssetBytes = 8L * 1024 * 1024 * 1024;
    private const long MaxNewAssetBytes = 512L * 1024 * 1024;
    private const int MaxPublishedVersions = 2;

    public Task<AssetLease> PrepareAsync(string sourceDirectory, CancellationToken cancellationToken) =>
        PrepareAsync(sourceDirectory, ReaderAssetScope.Full, cancellationToken);

    internal Task<AssetLease> PrepareAsync(string sourceDirectory, ReaderAssetPurpose purpose, CancellationToken cancellationToken) =>
        PrepareAsync(sourceDirectory, ReaderAssetLayout.ScopeFor(purpose), cancellationToken);

    private async Task<AssetLease> PrepareAsync(string sourceDirectory, ReaderAssetScope scope, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        AssetLease? created = null;
        try
        {
        var source = ExistingLocalDirectory(sourceDirectory);
        var wanted = LocalSourcePathPolicy.Validate(published.Root);
        var parent = ExistingLocalDirectory(Path.GetDirectoryName(wanted) ?? throw new IOException("Missing cache parent."));
        using var sourceLease = DirectoryLease.Open(source);
        using var parentLease = DirectoryLease.Open(parent);
        var sourceIdentityPath = sourceLease.FinalPath();
        var cacheIdentityPath = Path.Combine(parentLease.FinalPath(), Path.GetFileName(wanted));
        if (Contains(sourceIdentityPath, cacheIdentityPath) || Contains(cacheIdentityPath, sourceIdentityPath))
            throw new IOException("Asset source and cache must be separate.");
        sourceLease.Verify(); parentLease.Verify();
        published.EnsureRoot();
        var cache = ExistingLocalDirectory(published.Root);
        published.VerifyRoot();
        var sessionPath = ExistingLocalDirectory(session.SessionDirectory);
        stage.VerifyRoot();
        if (Contains(source, cache) || Contains(cache, source)) throw new IOException("Asset source and cache must be separate.");
        using var cacheLease = DirectoryLease.Open(cache, allowCreate: true);
        using var sessionLease = DirectoryLease.Open(sessionPath);
        var sessionIdentityPath = sessionLease.FinalPath();
        if (Contains(sourceIdentityPath, sessionIdentityPath) || Contains(sessionIdentityPath, sourceIdentityPath) ||
            cacheLease.VolumeSerial != sessionLease.VolumeSerial || Contains(cacheLease.FinalPath(), sessionIdentityPath) ||
            Contains(sessionIdentityPath, cacheLease.FinalPath()))
            throw new IOException("Reader stage must be separate and on the cache volume.");
        sourceLease.Verify(); parentLease.Verify();
        var manifestPath = Path.Combine(source, ManifestName);
        RequireOrdinaryFile(manifestPath);
        // Keep this read handle alive through publication; FileShare.Read denies writes and deletion.
        await using var manifestLease = OpenReadPinned(manifestPath);
        var manifest = await ReadBoundedAsync(manifestLease, MaxManifestBytes, cancellationToken).ConfigureAwait(false);
        var sourceEntries = ParseManifest(manifest);
        var digest = Convert.ToHexString(SHA256.HashData(manifest));
        var publicationName = ReaderAssetLayout.PublicationName(digest, scope);
        var target = Path.Combine(cache, publicationName);

        // The fixed per-cache lock excludes cooperating processes using different sources.
        // No wildcard cleanup or deletion; an interrupted lock file is reusable.
        using var lease = await AcquireLockAsync(cacheLease.Handle, cancellationToken).ConfigureAwait(false);
        sourceLease.Verify(); cacheLease.Verify(); sessionLease.Verify(); published.VerifyRoot();
        stage.VerifyRoot();
        var knownStages = ObserveStages(sessionPath);
        VerifyTreeNames(source, sourceEntries, cancellationToken, sourceFiles: true);
        if (scope == ReaderAssetScope.NativeText &&
            !ReaderAssetLayout.ValidNativeTextEntries(sourceEntries.Select(entry => entry.Path)))
            throw new InvalidDataException("Native text worker requires exactly the executable and its marker.");
        var entries = scope == ReaderAssetScope.Full ? sourceEntries : sourceEntries.FindAll(entry => ReaderAssetLayout.Includes(scope, entry.Path));
        if (entries.Count == 0) throw new InvalidDataException("Reader manifest has no assets for the requested scope.");
        if (Directory.Exists(target))
        {
            sourceLease.Verify(); cacheLease.Verify(); sessionLease.Verify(); published.VerifyRoot();
            stage.VerifyRoot();
            created = await FinishLeaseAsync(target, entries, manifest, digest, sourceLease, cacheLease, cancellationToken).ConfigureAwait(false);
        }
        else
        {
        if (File.Exists(target)) throw new IOException("Reader asset destination already exists.");
        var fullTarget = Path.Combine(cache, digest);
        if (scope != ReaderAssetScope.Full && Directory.Exists(fullTarget))
            throw new ReaderAssetPurposeFallbackException();
        // shortcut: a cache-only session cannot stage a later asset version; reopen the reader after capacity is recovered.
        if (session.CacheOnly)
            throw new OwnedStaging.ReaderWorkspace.ReaderSessionCapacityException([]);

        // The Java launcher has a path limit. Preserve a boundary-length existing workspace.
        if (scope == ReaderAssetScope.Java && !JavaRuntimePath.Fits(Path.Combine(target, "jre", "bin")) &&
            JavaRuntimePath.Fits(Path.Combine(fullTarget, "jre", "bin")))
            throw new ReaderAssetPurposeFallbackException();
        var canPublish = ValidateNewPublication(cache, digest, scope, sourceEntries, entries, manifest.Length, cancellationToken, out var previous);
        if (scope != ReaderAssetScope.Full)
        {
            foreach (var candidate in previous)
            {
                var prior = await TryPinEquivalentScopeAsync(candidate, scope, entries, cancellationToken).ConfigureAwait(false);
                if (prior is null) continue;
                created = FinishLease(prior, digest, sourceLease, cacheLease, cancellationToken);
                return created;
            }
        }
        if (!canPublish && scope != ReaderAssetScope.Full && !FitsTemporaryScopes(sourceEntries, manifest.Length))
            throw new ReaderAssetPurposeFallbackException();
        var stageBytes = manifest.Length + entries.Sum(entry => entry.Bytes);
        if (!canPublish && stageBytes + temporaryStages.Values.Sum(stage => stage.Bytes) > MaxNewAssetBytes)
            throw new OwnedStaging.ReaderWorkspace.ReaderSessionCapacityException([]);

        if (!knownStages || HasUnconfirmedStage || temporaryStages.ContainsKey(scope))
            throw new IOException("Reader asset preparation has a retained stage requiring review.");
        var owned = new OwnedStaging.OwnedAssetStage(session);
        Volatile.Write(ref activeStage, owned);
        try
        {
            owned.Create(ReserveStage, ConfirmStageCreated);
            var temporary = owned.Path;
            foreach (var entry in entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await CopyVerifiedAsync(source, owned, entry, previous, cancellationToken).ConfigureAwait(false);
            }
            // Keep the original source manifest. The publication name identifies the selected scope.
            await owned.WriteAsync(ManifestName, async output =>
            {
                await output.WriteAsync(manifest, cancellationToken).ConfigureAwait(false);
                await output.FlushAsync(cancellationToken).ConfigureAwait(false);
            }).ConfigureAwait(false);
            // A published tree must pass validation before rename. A private stage is checked under the final pinned handles.
            if (canPublish)
            {
                await VerifyTreeAsync(temporary, entries, manifest, cancellationToken).ConfigureAwait(false);
                stage.VerifyTree(temporary, entries.Select(entry => entry.Path), cancellationToken);
            }
            sourceLease.Verify(); cacheLease.Verify(); sessionLease.Verify(); published.VerifyRoot();
            stage.VerifyRoot();
            cancellationToken.ThrowIfCancellationRequested();
            if (canPublish)
            {
                owned.Publish(cacheLease.Handle, publicationName);
                Volatile.Write(ref activeStage, null);
                sourceLease.Verify(); cacheLease.Verify(); sessionLease.Verify(); published.VerifyRoot(); stage.VerifyRoot();
                ObserveStages(sessionPath);
                created = await FinishLeaseAsync(target, entries, manifest, digest, sourceLease, cacheLease, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                created = await FinishLeaseAsync(temporary, entries, manifest, digest, sourceLease, cacheLease, cancellationToken).ConfigureAwait(false);
                if (!temporaryStages.TryAdd(scope, new TemporaryStage(owned, stageBytes)))
                    throw new IOException("Temporary Reader scope already exists.");
                created.AttachTemporaryStage(this, scope, owned);
                Volatile.Write(ref activeStage, null);
            }
        }
        catch (Exception original) when (Search.Infrastructure.Reading.ReaderAssetFaultPolicy.IsKnownNonFatal(original))
        {
            if (created is null && owned.CanCleanup)
            {
                try
                {
                    owned.Cleanup();
                    ObserveStages(sessionPath);
                    Volatile.Write(ref activeStage, null);
                }
                catch (Exception cleanup) { throw new AggregateException(original, cleanup); }
            }
            throw;
        }
        }
        }
        catch (Exception error) when (Search.Infrastructure.Reading.ReaderAssetFaultPolicy.IsKnownNonFatal(error))
        {
            if (created is not null) ReleaseAfterFailure(created, error);
            throw;
        }
        return created ?? throw new IOException("Reader asset lease was not created.");
    }

    // The caller must hold this lease until every worker using Path has exited.
    public sealed class AssetLease : IDisposable
    {
        private readonly object gate = new();
        private readonly List<IDisposable?> handles;
        private readonly HashSet<int> unknown = [];
        private bool releasing, released;
        private ReaderAssetCache? temporaryOwner;
        private OwnedStaging.OwnedAssetStage? temporaryStage;
        private ReaderAssetScope temporaryScope;
        private bool temporaryCleanupFailed;
        private bool retryableBusy;
        internal Exception? ReleaseFailure { get; private set; }
        internal string? SourceManifestSha256 { get; set; }
        private readonly string path;
        internal AssetLease(string path, List<IDisposable?> handles) { this.path = path; this.handles = handles; }
        internal bool IsTemporary => temporaryStage is not null;
        internal void AttachTemporaryStage(ReaderAssetCache owner, ReaderAssetScope scope, OwnedStaging.OwnedAssetStage owned)
        {
            temporaryOwner = owner;
            temporaryScope = scope;
            temporaryStage = owned;
        }
        public string Path { get { lock (gate) return releasing || released ? throw new ObjectDisposedException(nameof(AssetLease)) : path; } }
        internal bool RetryableBusy { get { lock (gate) return retryableBusy; } }
        internal bool TryRelease()
        {
            lock (gate)
            {
                if (released) return true;
                releasing = true;
                retryableBusy = false;
                for (var i = handles.Count - 1; i >= 0; i--)
                {
                    if (handles[i] is null || unknown.Contains(i)) continue;
                    try { handles[i]!.Dispose(); handles[i] = null; }
                    catch (Exception error) when (Search.Infrastructure.Reading.ReaderAssetFaultPolicy.IsKnownNonFatal(error))
                    { unknown.Add(i); ReleaseFailure ??= error; }
                }
                // A Dispose exception has no per-handle proof of no effect. Never retry it blindly.
                if (unknown.Count != 0) return false;
                if (temporaryCleanupFailed) return false;
                if (temporaryStage is { } owned)
                {
                    try
                    {
                        if (!temporaryOwner!.ReleaseTemporaryStage(temporaryScope, owned)) { retryableBusy = true; return false; }
                        temporaryStage = null;
                        temporaryOwner = null;
                    }
                    catch (Exception error) when (Search.Infrastructure.Reading.ReaderAssetFaultPolicy.IsKnownNonFatal(error))
                    {
                        temporaryCleanupFailed = true;
                        ReleaseFailure ??= error;
                        return false;
                    }
                }
                released = true;
                return true;
            }
        }
        public void Dispose()
        {
            if (!TryRelease()) throw new IOException("Unable to confirm Reader asset lease release.", ReleaseFailure);
        }
    }

    private bool ReleaseTemporaryStage(ReaderAssetScope scope, OwnedStaging.OwnedAssetStage owned)
    {
        try
        {
            using var cache = DirectoryLease.Open(published.Root, allowCreate: true);
            published.VerifyRoot();
            SafeFileHandle guard;
            try { guard = OwnedStaging.OpenExclusiveAssetLock(cache.Handle); }
            catch (ReaderCapacityException) { return false; }
            using (guard)
            {
                cache.Verify(); published.VerifyRoot(); stage.VerifyRoot();
                if (!temporaryStages.TryGetValue(scope, out var expected) || !ReferenceEquals(expected.Owner, owned))
                    throw new IOException("Temporary stage ownership changed.");
                owned.Cleanup();
                if (!temporaryStages.TryRemove(scope, out _)) throw new IOException("Temporary stage ownership changed after cleanup.");
                ObserveStages(session.SessionDirectory);
            }
            return true;
        }
        catch (Exception error) when (ReaderAssetFaultPolicy.IsKnownNonFatal(error))
        {
            Volatile.Write(ref temporaryCleanupUncertain, 1);
            throw;
        }
    }

    private async Task<AssetLease> FinishLeaseAsync(string target, List<Entry> entries, byte[] manifest, string? digest,
        DirectoryLease source, DirectoryLease cache, CancellationToken token)
    {
        var result = await PinVerifiedTreeAsync(target, entries, manifest, token).ConfigureAwait(false);
        return FinishLease(result, digest, source, cache, token);
    }
    private AssetLease FinishLease(AssetLease result, string? digest, DirectoryLease source, DirectoryLease cache, CancellationToken token)
    {
        try
        {
            source.Verify(); cache.Verify(); published.VerifyRoot(); stage.VerifyRoot(); token.ThrowIfCancellationRequested();
            result.SourceManifestSha256 = digest;
            return result;
        }
        catch (Exception error) when (Search.Infrastructure.Reading.ReaderAssetFaultPolicy.IsKnownNonFatal(error)) { ReleaseAfterFailure(result, error); throw; }
    }
    private async Task<AssetLease> PinVerifiedTreeAsync(string target, List<Entry> entries, byte[] manifest, CancellationToken token)
    {
        var handles = new List<IDisposable?>();
        var owner = new AssetLease(target, handles);
        var directories = new List<DirectoryLease>();
        try
        {
            // Keep the published root and each manifest parent pinned before opening files.
            var rootLease = DirectoryLease.Open(target); directories.Add(rootLease); handles.Add(rootLease);
            PinAssetParents(target, entries.Select(entry => entry.Path), handles, directories, token);
            var pinnedManifest = OpenReadPinned(Path.Combine(target, ManifestName)); handles.Add(pinnedManifest);
            var observedManifest = await ReadBoundedAsync(pinnedManifest, MaxManifestBytes, token).ConfigureAwait(false);
            if (!observedManifest.AsSpan().SequenceEqual(manifest)) throw new InvalidDataException("Pinned Reader manifest differs.");
            foreach (var entry in entries)
            {
                token.ThrowIfCancellationRequested();
                var file = OpenReadPinned(SafePath(target, entry.Path)); handles.Add(file);
                if (file.Length != entry.Bytes) throw new InvalidDataException("Pinned Reader asset length differs.");
                var sha = await SHA256.HashDataAsync(file, token).ConfigureAwait(false);
                if (!string.Equals(Convert.ToHexString(sha), entry.Sha256, StringComparison.Ordinal))
                    throw new InvalidDataException("Pinned Reader asset checksum differs.");
            }
            VerifyTreeNames(target, entries, token);
            stage.VerifyTree(target, entries.Select(entry => entry.Path), token);
            foreach (var directory in directories) { token.ThrowIfCancellationRequested(); directory.Verify(); }
            stage.VerifyRoot();
            token.ThrowIfCancellationRequested();
            return owner;
        }
        catch (Exception error) when (Search.Infrastructure.Reading.ReaderAssetFaultPolicy.IsKnownNonFatal(error))
        {
            ReleaseAfterFailure(owner, error);
            throw;
        }
    }

    // Proof for reuse of authenticated parsed data. No worker executes from this source tree.
    internal async Task<AssetLease> PinJavaCacheSourceAsync(string sourceDirectory, CancellationToken token)
    {
        var source = ExistingLocalDirectory(sourceDirectory);
        var handles = new List<IDisposable?>();
        var owner = new AssetLease(source, handles);
        var directories = new List<DirectoryLease>();
        try
        {
            var root = DirectoryLease.Open(source); directories.Add(root); handles.Add(root);
            using var cacheRoot = DirectoryLease.Open(published.Root);
            using var sessionRoot = DirectoryLease.Open(session.SessionDirectory);
            var sourcePath = root.FinalPath();
            var cachePath = cacheRoot.FinalPath();
            var sessionPath = sessionRoot.FinalPath();
            if (Contains(sourcePath, cachePath) || Contains(cachePath, sourcePath) ||
                Contains(sourcePath, sessionPath) || Contains(sessionPath, sourcePath))
                throw new IOException("Reader asset source must be separate from its workspace.");
            published.VerifyRoot();
            stage.VerifyRoot();
            var pinnedManifest = OpenReadPinned(Path.Combine(source, ManifestName)); handles.Add(pinnedManifest);
            var manifest = await ReadBoundedAsync(pinnedManifest, MaxManifestBytes, token).ConfigureAwait(false);
            var entries = ParseManifest(manifest);
            var java = entries.Where(entry => ReaderAssetLayout.Includes(ReaderAssetScope.Java, entry.Path)).ToList();
            if (java.Count == 0) throw new InvalidDataException("Reader manifest has no Java assets.");
            if (java.Any(entry => entry.Brotli?.Template is not null))
                java.Add(entries.Single(entry => entry.Path == ReaderDeflateTemplate.LibraryPath));
            VerifyTreeNames(source, entries, token, sourceFiles: true);
            PinAssetParents(source, java.Select(entry => entry.SourcePath), handles, directories, token);
            foreach (var entry in java)
            {
                token.ThrowIfCancellationRequested();
                var file = OpenReadPinned(SafePath(source, entry.SourcePath)); handles.Add(file);
                if (file.Length != (entry.Brotli?.Bytes ?? entry.Bytes) ||
                    Convert.ToHexString(await SHA256.HashDataAsync(file, token).ConfigureAwait(false)) != (entry.Brotli?.Sha256 ?? entry.Sha256))
                    throw new InvalidDataException("Reader source checksum differs.");
            }
            foreach (var directory in directories) { token.ThrowIfCancellationRequested(); directory.Verify(); }
            cacheRoot.Verify(); sessionRoot.Verify(); published.VerifyRoot(); stage.VerifyRoot();
            token.ThrowIfCancellationRequested();
            owner.SourceManifestSha256 = Convert.ToHexString(SHA256.HashData(manifest));
            return owner;
        }
        catch (Exception error) when (ReaderAssetFaultPolicy.IsKnownNonFatal(error))
        {
            ReleaseAfterFailure(owner, error);
            throw;
        }
    }

    private static void PinAssetParents(string root, IEnumerable<string> paths, List<IDisposable?> handles,
        List<DirectoryLease> directories, CancellationToken token)
    {
        var relativeDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in paths)
        {
            for (var end = path.LastIndexOf('/'); end >= 0; end = path.LastIndexOf('/', end - 1))
                relativeDirectories.Add(path[..end]);
        }
        foreach (var relative in relativeDirectories.OrderBy(value => value.Length).ThenBy(value => value, StringComparer.OrdinalIgnoreCase))
        {
            token.ThrowIfCancellationRequested();
            var directory = DirectoryLease.Open(SafePath(root, relative));
            directories.Add(directory); handles.Add(directory);
        }
    }

    // Used only to choose a workspace; PrepareAsync pins and validates the source again.
    internal static string CurrentManifestDigest(string sourceDirectory, Action confirmClosed)
    {
        ArgumentNullException.ThrowIfNull(confirmClosed);
        DirectoryLease? sourceLease = null;
        FileStream? input = null;
        var sourceAttempted = false; var inputAttempted = false;
        var sourceResolved = false; var inputResolved = false;
        Exception? operationFailure = null;
        try
        {
            var source = ExistingLocalDirectory(sourceDirectory);
            sourceAttempted = true;
            sourceLease = DirectoryLease.Open(source, failureClosed: () => sourceResolved = true);
            sourceResolved = true;
            var path = Path.Combine(source, ManifestName);
            RequireOrdinaryFile(path);
            inputAttempted = true;
            input = OpenReadPinned(path, () => inputResolved = true);
            inputResolved = true;
            if (input.Length is < 1 or > MaxManifestBytes) throw new InvalidDataException("Reader manifest length is invalid.");
            var bytes = new byte[(int)input.Length];
            input.ReadExactly(bytes);
            if (input.ReadByte() != -1) throw new IOException("Reader manifest changed.");
            _ = ParseManifest(bytes);
            return Convert.ToHexString(SHA256.HashData(bytes));
        }
        catch (Exception error) { operationFailure = error; throw; }
        finally
        {
            Exception? cleanupFailure = null;
            try { input?.Dispose(); } catch (Exception error) { cleanupFailure = error; }
            try { sourceLease?.Dispose(); }
            catch (Exception error) { cleanupFailure = cleanupFailure is null ? error : new AggregateException(cleanupFailure, error); }
            if (cleanupFailure is not null)
            {
                Search.Infrastructure.Runtime.ReaderFaultPolicy.ThrowReadCleanupFailure(operationFailure, cleanupFailure, CancellationToken.None);
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(cleanupFailure).Throw();
            }
            if ((!sourceAttempted || sourceResolved) && (!inputAttempted || inputResolved)) confirmClosed();
        }
    }

    private static List<Entry> ParseManifest(byte[] bytes)
    {
        using var json = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 32 });
        var root = json.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("schema", out var schema) || schema.GetInt32() != 1 ||
            !root.TryGetProperty("platform", out var platform) || platform.GetString() != "windows-x64" ||
            !root.TryGetProperty("files", out var files) || files.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("Invalid Reader manifest.");
        var entries = new List<Entry>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ManifestName };
        var sourceNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ManifestName };
        long total = 0;
        foreach (var value in files.EnumerateArray())
        {
            if (entries.Count == MaxEntries || value.ValueKind != JsonValueKind.Object ||
                !value.TryGetProperty("path", out var path) || path.ValueKind != JsonValueKind.String ||
                !value.TryGetProperty("bytes", out var size) || !size.TryGetInt64(out var length) || length < 0 ||
                !value.TryGetProperty("sha256", out var hash) || hash.ValueKind != JsonValueKind.String)
                throw new InvalidDataException("Invalid Reader manifest entry.");
            var name = ValidateRelative(path.GetString()!);
            var sha = hash.GetString()!;
            if (sha.Length != 64 || !sha.All(Uri.IsHexDigit) || !names.Add(name)) throw new InvalidDataException("Duplicate or invalid Reader entry.");
            total = checked(total + length);
            if (total > MaxAssetBytes) throw new InvalidDataException("Reader assets exceed the safety limit.");
            StoredEntry? brotli = null;
            if (value.TryGetProperty("brotli", out var packed))
            {
                if (!ReaderAssetLayout.CanStoreCompressed(name) || packed.ValueKind != JsonValueKind.Object ||
                    !packed.TryGetProperty("bytes", out var packedSize) || !packedSize.TryGetInt64(out var storedBytes) ||
                    storedBytes <= 0 || storedBytes >= length || !packed.TryGetProperty("sha256", out var packedHash) ||
                    packedHash.ValueKind != JsonValueKind.String || packedHash.GetString() is not { Length: 64 } storedHash ||
                    !storedHash.All(Uri.IsHexDigit))
                    throw new InvalidDataException("Invalid compressed Reader entry.");
                ReaderDeflateTemplate? template = null;
                if (packed.TryGetProperty("codec", out var codec))
                {
                    if (codec.ValueKind != JsonValueKind.String ||
                        !packed.TryGetProperty("expandedBytes", out var expanded) || expanded.ValueKind != JsonValueKind.Number ||
                        !expanded.TryGetInt64(out var declared))
                        throw new InvalidDataException("Invalid Reader parser template manifest.");
                    template = ReaderDeflateTemplate.Match(name, codec.GetString(), length, sha, storedBytes, storedHash, declared)
                        ?? throw new InvalidDataException("Invalid Reader parser template manifest.");
                }
                brotli = new(storedBytes, storedHash.ToUpperInvariant(), template);
            }
            var entry = new Entry(name, length, sha.ToUpperInvariant(), brotli);
            if (!sourceNames.Add(entry.SourcePath)) throw new InvalidDataException("Duplicate stored Reader entry.");
            entries.Add(entry);
        }
        if (entries.Count == 0) throw new InvalidDataException("Reader manifest is empty.");
        if (entries.Any(entry => entry.Brotli?.Template is not null) &&
            !entries.Any(entry => entry.Path == ReaderDeflateTemplate.LibraryPath && entry.Brotli is null &&
                entry.Bytes == ReaderDeflateTemplate.LibraryBytes && entry.Sha256 == ReaderDeflateTemplate.LibrarySha256))
            throw new InvalidDataException("Reader parser template requires its pinned compression library.");
        return entries;
    }

    internal static string ValidateRelative(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Length > 1024 || path.Contains('\\') || Path.IsPathRooted(path))
            throw new InvalidDataException("Invalid Reader asset path.");
        var parts = path.Split('/');
        foreach (var part in parts)
        {
            if (part.Length is < 1 or > 255 || part is "." or ".." || part.EndsWith(' ') || part.EndsWith('.') ||
                part.Any(c => c < 32 || "<>:\"|?*".Contains(c))) throw new InvalidDataException("Unsafe Reader asset path.");
            var device = part.Split('.')[0].TrimEnd(' ');
            if (device.Equals("CON", StringComparison.OrdinalIgnoreCase) || device.Equals("PRN", StringComparison.OrdinalIgnoreCase) ||
                device.Equals("AUX", StringComparison.OrdinalIgnoreCase) || device.Equals("NUL", StringComparison.OrdinalIgnoreCase) ||
                device.Equals("CONIN$", StringComparison.OrdinalIgnoreCase) || device.Equals("CONOUT$", StringComparison.OrdinalIgnoreCase) ||
                device.Equals("CLOCK$", StringComparison.OrdinalIgnoreCase) ||
                device.Length == 4 && (device.StartsWith("COM", StringComparison.OrdinalIgnoreCase) || device.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)) &&
                (device[3] is >= '1' and <= '9' or '¹' or '²' or '³'))
                throw new InvalidDataException("Reserved Reader asset name.");
        }
        return string.Join('/', parts);
    }

    private static string SafePath(string root, string relative)
    {
        var path = Path.GetFullPath(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));
        if (!path.StartsWith(Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Reader asset path escapes its root.");
        return path;
    }

    private static bool Contains(string parent, string child) =>
        string.Equals(parent, child, StringComparison.OrdinalIgnoreCase) ||
        child.StartsWith(Path.TrimEndingDirectorySeparator(parent) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    private static string ExistingLocalDirectory(string path)
    {
        var full = LocalSourcePathPolicy.Validate(path);
        if (!Directory.Exists(full) || (File.GetAttributes(full) & FileAttributes.ReparsePoint) != 0) throw new IOException("Reader directory unavailable or linked.");
        var normalized = Path.TrimEndingDirectorySeparator(full);
        var volumeRoot = Path.TrimEndingDirectorySeparator(Path.GetPathRoot(normalized) ?? throw new IOException("Reader directory has no volume root."));
        if (string.Equals(normalized, volumeRoot, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Reader source and cache may not be a volume root.");
        return normalized;
    }
    private sealed class DirectoryLease : IDisposable
    {
        private const uint FileListDirectory = 0x1;
        private const uint FileReadAttributes = 0x80;
        private const uint ShareReadWrite = 0x1 | 0x2; // Deliberately excludes FILE_SHARE_DELETE.
        private const uint OpenExisting = 3;
        private const uint BackupSemantics = 0x02000000;
        private const uint OpenReparsePoint = 0x00200000;
        private readonly string path;
        private readonly SafeFileHandle handle;
        private readonly (uint Volume, uint High, uint Low) identity;
        private DirectoryLease(string path, SafeFileHandle handle, (uint Volume, uint High, uint Low) identity)
        { this.path = path; this.handle = handle; this.identity = identity; }

        internal static DirectoryLease Open(string path, bool allowCreate = false, Action? failureClosed = null)
        {
            try { ExistingLocalDirectory(path); }
            catch { failureClosed?.Invoke(); throw; }
            var handle = CreateFileW(@"\\?\" + path, FileListDirectory | FileReadAttributes | (allowCreate ? 0x6u : 0u), ShareReadWrite, IntPtr.Zero, OpenExisting,
                BackupSemantics | OpenReparsePoint, IntPtr.Zero);
            if (handle.IsInvalid)
            {
                var error = Marshal.GetLastWin32Error(); handle.Dispose(); failureClosed?.Invoke();
                throw new Win32Exception(error, "Cannot hold Reader directory identity.");
            }
            try { return new DirectoryLease(path, handle, Inspect(handle)); }
            catch { handle.Dispose(); failureClosed?.Invoke(); throw; }
        }

        internal string FinalPath()
        {
            var buffer = new StringBuilder(32768);
            var length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Capacity, 1);
            if (length == 0 || length >= buffer.Capacity || !buffer.ToString().StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase))
                throw new IOException("Cannot resolve Reader directory to a local volume.");
            return Path.TrimEndingDirectorySeparator(buffer.ToString());
        }
        internal uint VolumeSerial => identity.Volume;
        internal SafeFileHandle Handle => handle;
        internal void Verify()
        {
            if (Inspect(handle) != identity) throw new IOException("Held Reader directory identity changed.");
            using var current = Open(path);
            if (current.identity != identity) throw new IOException("Reader directory path now identifies another object.");
        }

        private static (uint Volume, uint High, uint Low) Inspect(SafeFileHandle file)
        {
            if (!GetFileInformationByHandle(file, out var value)) throw new Win32Exception(Marshal.GetLastWin32Error(), "Cannot read Reader directory identity.");
            if ((value.Attributes & (uint)FileAttributes.ReparsePoint) != 0 || (value.Attributes & (uint)FileAttributes.Directory) == 0 ||
                (value.IndexHigh | value.IndexLow) == 0)
                throw new IOException("Reader directory is linked, invalid, or has no usable identity.");
            return (value.VolumeSerial, value.IndexHigh, value.IndexLow);
        }
        public void Dispose() => handle.Dispose();
    }
    private static void RequireOrdinaryFile(string path)
    {
        LocalSourcePathPolicy.Validate(path);
        var attributes = File.GetAttributes(path);
        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0) throw new IOException("Reader asset is not a normal file.");
    }
    private static FileStream OpenReadPinned(string path, Action? failureClosed = null)
    {
        try { RequireOrdinaryFile(path); }
        catch { failureClosed?.Invoke(); throw; }
        // FILE_FLAG_OPEN_REPARSE_POINT inspects the final entry; no write/delete sharing.
        var handle = CreateFileW(@"\\?\" + path, 0x80000000, 0x1, IntPtr.Zero, 3, 0x40000000 | 0x08000000 | 0x00200000, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error(); handle.Dispose(); failureClosed?.Invoke();
            throw new Win32Exception(error, "Cannot open Reader asset without following links.");
        }
        try
        {
            if (!GetFileInformationByHandle(handle, out var value)) throw new Win32Exception(Marshal.GetLastWin32Error(), "Cannot inspect Reader asset.");
            if ((value.Attributes & ((uint)FileAttributes.Directory | (uint)FileAttributes.ReparsePoint | (uint)FileAttributes.Device)) != 0)
                throw new IOException("Reader asset is linked or not a normal file.");
            return new FileStream(handle, FileAccess.Read, 65536, isAsync: true);
        }
        catch { handle.Dispose(); failureClosed?.Invoke(); throw; }
    }
    private async Task<AssetLease?> TryPinEquivalentScopeAsync(string candidate, ReaderAssetScope scope, List<Entry> entries, CancellationToken token)
    {
        // Only a complete match of decoded outputs can cross release identities. The full converter tree always needs its exact manifest.
        try
        {
            byte[] manifest;
            using (var directory = DirectoryLease.Open(candidate))
            {
                manifest = await ReadBoundedAsync(Path.Combine(candidate, ManifestName), MaxManifestBytes, token).ConfigureAwait(false);
                directory.Verify();
            }
            if (ReaderAssetLayout.PublicationName(Convert.ToHexString(SHA256.HashData(manifest)), scope) != Path.GetFileName(candidate))
                return null;
            var outputs = ParseManifest(manifest).Where(entry => ReaderAssetLayout.Includes(scope, entry.Path))
                .Select(entry => (entry.Path, entry.Bytes, entry.Sha256)).ToHashSet();
            if (outputs.Count != entries.Count || entries.Any(entry => !outputs.Contains((entry.Path, entry.Bytes, entry.Sha256))))
                return null;
            return await PinVerifiedTreeAsync(candidate, entries, manifest, token).ConfigureAwait(false);
        }
        catch (Exception error) when ((error is IOException or InvalidDataException or UnauthorizedAccessException or Win32Exception
            or JsonException or FormatException or InvalidOperationException or OverflowException) &&
            !error.Data.Contains("ReaderAssetCleanupFailure") && ReaderAssetFaultPolicy.IsKnownNonFatal(error))
        {
            // A damaged previous installation is optional. Build the requested version from the verified source normally.
            return null;
        }
    }

    private static bool ValidateNewPublication(string cache, string digest, ReaderAssetScope requestedScope, List<Entry> sourceEntries,
        List<Entry> selectedEntries, int manifestBytes, CancellationToken token, out List<string> previous)
    {
        previous = [];
        var bytes = manifestBytes + selectedEntries.Sum(entry => entry.Bytes);
        if (bytes > MaxNewAssetBytes) throw new IOException("Reader assets exceed the new cache size limit.");
        var versions = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in Directory.EnumerateFileSystemEntries(cache))
        {
            token.ThrowIfCancellationRequested();
            var name = Path.GetFileName(path);
            if (StringComparer.Ordinal.Equals(name, "reader-assets.lock")) continue;
            var attributes = File.GetAttributes(path);
            if (!ReaderAssetLayout.TryParsePublicationName(name, out var version, out var scope) ||
                (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != FileAttributes.Directory)
                throw new IOException("Reader cache contains an unknown entry; it was retained.");
            if (versions.Add(version) && versions.Count > MaxPublishedVersions)
                throw new IOException("Reader cache contains too many versions; they were retained.");
            if (StringComparer.Ordinal.Equals(version, digest))
                bytes += manifestBytes + sourceEntries.Where(entry => ReaderAssetLayout.Includes(scope, entry.Path)).Sum(entry => entry.Bytes);
            else if (scope == (requestedScope == ReaderAssetScope.Full ? ReaderAssetScope.Java : requestedScope))
                previous.Add(path);
        }
        return bytes <= MaxNewAssetBytes && (versions.Contains(digest) || versions.Count < MaxPublishedVersions);
    }

    private static bool FitsTemporaryScopes(List<Entry> entries, int manifestBytes)
    {
        // Keep enough room for a later converter even if every scoped worker is already live.
        var bytes = 4L * manifestBytes + entries.Sum(entry => entry.Bytes);
        foreach (var entry in entries)
        {
            if (ReaderAssetLayout.Includes(ReaderAssetScope.Java, entry.Path) ||
                ReaderAssetLayout.Includes(ReaderAssetScope.Managed, entry.Path))
                bytes += entry.Bytes;
            if (ReaderAssetLayout.Includes(ReaderAssetScope.NativeText, entry.Path))
                bytes += entry.Bytes;
        }
        return bytes <= MaxNewAssetBytes;
    }

    private static async Task<SafeFileHandle> AcquireLockAsync(SafeFileHandle cache, CancellationToken token)
    {
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        while (true)
        {
            token.ThrowIfCancellationRequested();
            try { return OwnedStaging.OpenExclusiveAssetLock(cache); }
            catch (ReaderCapacityException) when (System.Diagnostics.Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(2))
            {
                await Task.Delay(100, token).ConfigureAwait(false);
            }
        }
    }

    private static async Task<byte[]> ReadBoundedAsync(string path, int max, CancellationToken token)
    {
        RequireOrdinaryFile(path);
        await using var input = OpenReadPinned(path);
        return await ReadBoundedAsync(input, max, token).ConfigureAwait(false);
    }

    private static async Task<byte[]> ReadBoundedAsync(FileStream input, int max, CancellationToken token)
    {
        if (input.Length is < 1 || input.Length > max) throw new InvalidDataException("Reader manifest length is invalid.");
        var bytes = new byte[(int)input.Length];
        await input.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
        if (await input.ReadAsync(new byte[1], token).ConfigureAwait(false) != 0) throw new IOException("Reader manifest changed.");
        return bytes;
    }

    private static async Task<FileStream?> TryOpenRestoredTemplateAsync(string publication, Entry entry, CancellationToken token)
    {
        var directories = new List<DirectoryLease>();
        FileStream? file = null;
        var verified = false;
        try
        {
            directories.Add(DirectoryLease.Open(publication));
            for (var separator = entry.Path.IndexOf('/'); separator >= 0; separator = entry.Path.IndexOf('/', separator + 1))
                directories.Add(DirectoryLease.Open(SafePath(publication, entry.Path[..separator])));
            file = OpenReadPinned(SafePath(publication, entry.Path));
            if (file.Length != entry.Bytes ||
                Convert.ToHexString(await SHA256.HashDataAsync(file, token).ConfigureAwait(false)) != entry.Sha256)
                return null;
            foreach (var directory in directories) directory.Verify();
            file.Position = 0;
            verified = true;
            return file;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception)
        {
            return null;
        }
        finally
        {
            if (!verified) file?.Dispose();
            foreach (var directory in directories) directory.Dispose();
        }
    }

    private static async Task CopyVerifiedAsync(string source, OwnedStaging.OwnedAssetStage stage, Entry entry,
        List<string> previous, CancellationToken token)
    {
        var sourcePath = SafePath(source, entry.SourcePath);
        await using var input = OpenReadPinned(sourcePath);
        if (input.Length != (entry.Brotli?.Bytes ?? entry.Bytes)) throw new InvalidDataException("Reader source length differs.");
        if (entry.Brotli is { } stored)
        {
            var storedHash = await SHA256.HashDataAsync(input, token).ConfigureAwait(false);
            if (!string.Equals(Convert.ToHexString(storedHash), stored.Sha256, StringComparison.Ordinal))
                throw new InvalidDataException("Compressed Reader source checksum differs.");
            input.Position = 0;
        }
        if (entry.Brotli?.Template is { } template)
        {
            var libraryPath = SafePath(source, ReaderDeflateTemplate.LibraryPath);
            using var codecDirectory = DirectoryLease.Open(Path.GetDirectoryName(libraryPath)!);
            await using var library = OpenReadPinned(libraryPath);
            foreach (var publication in previous)
            {
                // Resolve an optional source before reserving the destination file.
                await using var restored = await TryOpenRestoredTemplateAsync(publication, entry, token).ConfigureAwait(false);
                if (restored is null) continue;
                await ReaderDeflateTemplate.VerifyLibraryAsync(library, token).ConfigureAwait(false);
                await stage.WriteAsync(entry.Path, async output =>
                {
                    await restored.CopyToAsync(output, 65536, token).ConfigureAwait(false);
                    await output.FlushAsync(token).ConfigureAwait(false);
                }).ConfigureAwait(false);
                codecDirectory.Verify();
                return;
            }
            await stage.WriteAsync(entry.Path, async output =>
            {
                // VerifyTreeAsync checks the reconstructed original hash before publication.
                await template.RestoreAsync(libraryPath, library, input, output, template.ExpandedBytes, entry.Bytes, token).ConfigureAwait(false);
                await output.FlushAsync(token).ConfigureAwait(false);
            }).ConfigureAwait(false);
            codecDirectory.Verify();
            return;
        }
        using var decoder = entry.Brotli is null ? null : new BrotliStream(input, CompressionMode.Decompress, leaveOpen: true);
        Stream contents = decoder is null ? input : decoder;
        await stage.WriteAsync(entry.Path, async output =>
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[65536]; long total = 0;
            int read;
            while ((read = await contents.ReadAsync(buffer, token).ConfigureAwait(false)) != 0)
            {
                total = checked(total + read);
                if (total > entry.Bytes) throw new InvalidDataException("Reader source grew while copying.");
                hash.AppendData(buffer, 0, read);
                await output.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
            }
            if (total != entry.Bytes || !string.Equals(Convert.ToHexString(hash.GetHashAndReset()), entry.Sha256, StringComparison.Ordinal))
                throw new InvalidDataException("Reader source checksum differs.");
            await output.FlushAsync(token).ConfigureAwait(false);
        }).ConfigureAwait(false);
    }
    private static async Task VerifyTreeAsync(string root, List<Entry> entries, byte[] manifest, CancellationToken token)
    {
        VerifyTreeNames(root, entries, token);
        var currentManifest = await ReadBoundedAsync(Path.Combine(root, ManifestName), MaxManifestBytes, token).ConfigureAwait(false);
        if (!currentManifest.AsSpan().SequenceEqual(manifest)) throw new InvalidDataException("Reader cached manifest differs.");
        foreach (var entry in entries)
        {
            token.ThrowIfCancellationRequested();
            var path = SafePath(root, entry.Path); RequireOrdinaryFile(path);
            await using var input = OpenReadPinned(path);
            if (input.Length != entry.Bytes) throw new InvalidDataException("Reader cached length differs.");
            var hash = await SHA256.HashDataAsync(input, token).ConfigureAwait(false);
            if (!string.Equals(Convert.ToHexString(hash), entry.Sha256, StringComparison.Ordinal)) throw new InvalidDataException("Reader cached checksum differs.");
        }
    }

    private static void VerifyTreeNames(string root, List<Entry> entries, CancellationToken token, bool sourceFiles = false)
    {
        ExistingLocalDirectory(root);
        var expectedFiles = new HashSet<string>(entries.Select(e => sourceFiles ? e.SourcePath : e.Path), StringComparer.OrdinalIgnoreCase) { ManifestName };
        var expectedDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in expectedFiles)
        {
            var at = path.LastIndexOf('/');
            while (at >= 0) { expectedDirectories.Add(path[..at]); at = path.LastIndexOf('/', at - 1); }
        }
        var actualFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var actualDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pending = new Stack<string>(); pending.Push(root);
        while (pending.TryPop(out var current))
        {
            token.ThrowIfCancellationRequested();
            foreach (var path in Directory.EnumerateFileSystemEntries(current))
            {
                token.ThrowIfCancellationRequested();
                var attributes = File.GetAttributes(path);
                if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0) throw new IOException("Linked or device Reader asset.");
                var relative = Path.GetRelativePath(root, path).Replace('\\', '/');
                if ((attributes & FileAttributes.Directory) != 0) { if (!actualDirectories.Add(relative)) throw new IOException("Duplicate directory."); pending.Push(path); }
                else if (!actualFiles.Add(relative)) throw new IOException("Duplicate file.");
            }
        }
        if (!expectedFiles.SetEquals(actualFiles) || !expectedDirectories.SetEquals(actualDirectories)) throw new IOException("Reader cache contains missing or unexpected entries.");
    }
    private sealed record StoredEntry(long Bytes, string Sha256, ReaderDeflateTemplate? Template);
    private sealed record Entry(string Path, long Bytes, string Sha256, StoredEntry? Brotli)
    {
        internal string SourcePath => Brotli is null ? Path : Path + ".br";
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        internal uint Attributes;
        internal System.Runtime.InteropServices.ComTypes.FILETIME CreationTime, AccessTime, WriteTime;
        internal uint VolumeSerial, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, StringBuilder path, uint length, uint flags);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint desiredAccess, uint shareMode, IntPtr securityAttributes,
        uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetFileInformationByHandle(SafeFileHandle file, out ByHandleFileInformation information);

}
