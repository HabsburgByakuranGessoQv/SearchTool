using Search.Infrastructure.Files;
using SharedLeaseDraft;

namespace Search.Infrastructure.Reading;

internal sealed partial class OwnedStaging
{
    // The owning Host must keep its existing exclusive writer lock open throughout use.
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    internal sealed class ReaderResourceSession
    {
        private string dataPath;
        private readonly string assetSource;
        private readonly FileStream writerLock;
        private ReaderWorkspace? workspace;
        private ReaderWorkspace.WorkspaceAttempt? workspaceAttempt;
        private OwnedStaging? session;
        private Reservation? initializationReservation;
        private ReaderAssetsRuntime? assets;
        private readonly Dictionary<string, ReaderResourceSession> alternates = new(StringComparer.Ordinal);
        private readonly object closeGate = new();
        private bool closing, initializationAttempted, initialized, initializationUncertain, sessionDelivered;
        private bool selectionProbeStarted, selectionProbeClosed, selectionAnchorClosed;
        private Exception? initializationFailure;
        private Task<bool>? closeAttempt;

        // The caller stores this owner before initialization can acquire resources.
        internal ReaderResourceSession(string dataPath, string assetSource, FileStream writerLock)
        {
            this.dataPath = dataPath; this.assetSource = assetSource; this.writerLock = writerLock;
        }

        internal void Initialize() => Initialize(null);

        internal void InitializeForPurpose(ReaderAssetPurpose purpose) => Initialize(null, null, purpose);

        // The optional callback lets the reader checks inject a failure after session ownership is established.
        internal void Initialize(Action? afterSessionOwned) => Initialize(afterSessionOwned, null, null);

        private void Initialize(Action? afterSessionOwned, string? existingCacheRoot, ReaderAssetPurpose? purpose)
        {
            if (initializationAttempted) throw new InvalidOperationException("Reader initialization already attempted.");
            initializationAttempted = true;
            try
            {
                dataPath = LocalSourcePathPolicy.Validate(dataPath);
                if (!writerLock.CanRead || !writerLock.CanWrite || writerLock.SafeFileHandle.IsInvalid || writerLock.SafeFileHandle.IsClosed)
                    throw new IOException("Data writer lock is unavailable.");
                // Until the workspace opener returns, a failed attempt may own resources internally.
                initializationUncertain = true;
                var expectedData = VerifyWriterLock(dataPath, writerLock);
                (workspace, session) = existingCacheRoot is null
                    ? ReaderWorkspace.OpenAndCreateSession(dataPath, assetSource, purpose, expectedData,
                        () => VerifyWriterLock(dataPath, writerLock), this)
                    : ReaderWorkspace.OpenExistingCachedSession(dataPath, assetSource, existingCacheRoot, purpose!.Value, expectedData,
                        () => VerifyWriterLock(dataPath, writerLock), this);
                sessionDelivered = true;
                afterSessionOwned?.Invoke();
                VerifyWriterLock(dataPath, writerLock);
                assets = new ReaderAssetsRuntime(assetSource, workspace.PublishedPath, session,
                    existingCacheRoot is null ? BorrowAlternateAsync : null);
                VerifyWriterLock(dataPath, writerLock);
                initialized = true;
            }
            catch (Exception original)
            {
                initializationFailure = original;
                if (!sessionDelivered && workspace is null && workspaceAttempt is null && session is null &&
                    initializationReservation is null && (!selectionProbeStarted || selectionAnchorClosed) &&
                    (original is ReaderWorkspace.ReaderSessionCapacityException ||
                    selectionProbeStarted && selectionProbeClosed && ReaderAssetFaultPolicy.IsKnownNonFatal(original)))
                    initializationUncertain = false;
                if (sessionDelivered && workspace is not null && session is not null)
                {
                    try
                    {
                        // No asset has been borrowed before Initialize returns.
                        VerifyWriterLock(dataPath, writerLock);
                        _ = workspace!.SessionsPath;
                        session!.DeleteAfterWorker();
                        ConfirmSessionReleased();
                        session!.Dispose();
                        workspace!.Dispose();
                        assets = null; session = null; workspace = null; initializationReservation = null;
                        sessionDelivered = false;
                        initializationUncertain = false;
                    }
                    catch (Exception cleanup)
                    {
                        initializationFailure = new AggregateException(original, cleanup);
                        throw initializationFailure;
                    }
                }
                throw;
            }
        }

        internal void PrepareRecoveryWorkspace(bool createOnly = false)
        {
            if (initializationAttempted) throw new InvalidOperationException("Reader initialization already attempted.");
            initializationAttempted = true;
            try
            {
                dataPath = LocalSourcePathPolicy.Validate(dataPath);
                if (!writerLock.CanRead || !writerLock.CanWrite || writerLock.SafeFileHandle.IsInvalid || writerLock.SafeFileHandle.IsClosed)
                    throw new IOException("Data writer lock is unavailable.");
                _ = ReadIdentity(writerLock.SafeFileHandle, false);
                initializationUncertain = true;
                var expectedData = VerifyWriterLock(dataPath, writerLock);
                ReaderWorkspace.PrepareRecoveryWorkspace(dataPath, expectedData, () => VerifyWriterLock(dataPath, writerLock), this, createOnly);
                StartSelectionProbe();
                VerifyWriterLock(dataPath, writerLock);
                ConfirmSelectionProbeClosed();
                initializationUncertain = false;
            }
            catch (Exception original)
            {
                initializationFailure = original;
                if (selectionProbeStarted && selectionProbeClosed && selectionAnchorClosed && workspace is null &&
                    workspaceAttempt is null && session is null && initializationReservation is null && assets is null &&
                    ReaderAssetFaultPolicy.IsKnownNonFatal(original)) initializationUncertain = false;
                throw;
            }
        }

        internal void TrackWorkspaceAttempt(ReaderWorkspace.WorkspaceAttempt value) => workspaceAttempt = value;
        internal void ClearWorkspaceAttempt(ReaderWorkspace.WorkspaceAttempt value)
        {
            if (!ReferenceEquals(workspaceAttempt, value)) throw new InvalidOperationException("Reader workspace attempt ownership changed.");
            workspaceAttempt = null;
        }
        internal void TrackWorkspace(ReaderWorkspace value) => workspace = value;
        internal void ClearWorkspace(ReaderWorkspace value)
        {
            if (!ReferenceEquals(workspace, value)) throw new InvalidOperationException("Reader workspace ownership changed.");
            workspace = null;
        }
        internal void TrackReservation(Reservation value) => initializationReservation = value;
        internal void TrackSession(OwnedStaging value) => session = value;
        internal void StartSelectionProbe() { selectionProbeStarted = true; selectionProbeClosed = false; }
        internal void ConfirmSelectionProbeClosed() => selectionProbeClosed = true;
        internal void ConfirmSelectionAnchorClosed() => selectionAnchorClosed = true;
        internal bool CanRetryAfterInitializationFailure =>
            initializationAttempted && !initialized && !closing && !initializationUncertain && !sessionDelivered &&
            initializationFailure is not null && ReaderAssetFaultPolicy.IsKnownNonFatal(initializationFailure) && assets is null &&
            workspace is null && workspaceAttempt is null && session is null && initializationReservation is null;
        private void ConfirmSessionReleased()
        {
            lock (reservationGate)
                if (initializationReservation is null || !initializationReservation.Released ||
                    !ReferenceEquals(initializationReservation.Lease, session))
                    throw new IOException("Reader session release could not be confirmed.");
        }
        internal void EnsureReady()
        {
            if (!initialized) throw new IOException("读取组件初始化失败。", initializationFailure);
        }
        internal string WorkingDirectory
        {
            get
            {
                lock (closeGate)
                {
                    ObjectDisposedException.ThrowIf(closing, this);
                    VerifyWriterLock(dataPath, writerLock);
                    _ = workspace!.SessionsPath;
                    return session!.SessionDirectory;
                }
            }
        }

        internal object AssetOwner(ReaderAssetPurpose purpose) => assets!.AssetOwner(purpose);

        internal Task<SharedReaderLease.BorrowedLease> BorrowAsync(ReaderAssetPurpose purpose, CancellationToken cancellationToken)
        {
            lock (closeGate)
                return CheckedAssets(cancellationToken).BorrowAsync(purpose, cancellationToken);
        }

        internal SharedReaderLease.BorrowedLease? TryBorrowJavaCacheProof(CancellationToken token)
        {
            lock (closeGate)
                return CheckedAssets(token).TryBorrowJavaCacheProof(token);
        }

        internal Task<SharedReaderLease.BorrowedLease> BorrowJavaCacheProofAsync(CancellationToken token)
        {
            lock (closeGate)
                return CheckedAssets(token).BorrowJavaCacheProofAsync(token);
        }

        private ReaderAssetsRuntime CheckedAssets(CancellationToken cancellationToken)
        {
            ObjectDisposedException.ThrowIf(closing, this);
            cancellationToken.ThrowIfCancellationRequested();
            VerifyWriterLock(dataPath, writerLock);
            _ = workspace!.PublishedPath;
            return assets!;
        }

        private async Task<IReaderAssetLease?> BorrowAlternateAsync(ReaderAssetPurpose purpose, CancellationToken cancellationToken)
        {
            // Runtime serializes preparation. All scopes borrowing a given alternate share its cache and leases.
            foreach (var name in ReaderWorkspace.OtherRootNames(workspace!.RootName))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (alternates.TryGetValue(name, out var previous) && previous.closing)
                    await CloseAlternateAsync(name, previous, cancellationToken).ConfigureAwait(false);
                var firstAttempt = !alternates.TryGetValue(name, out var candidate);
                candidate ??= new ReaderResourceSession(dataPath, assetSource, writerLock);
                try
                {
                    if (firstAttempt)
                    {
                        alternates.Add(name, candidate);
                        candidate.Initialize(null, name, purpose);
                    }
                    candidate.EnsureReady();
                    var borrowed = await candidate.BorrowAsync(purpose, cancellationToken).ConfigureAwait(false);
                    return ReaderAssetsRuntime.HoldBorrow(borrowed, cancellationToken);
                }
                catch (Exception error) when (((error is ReaderWorkspace.ExistingCacheUnavailableException or ReaderAssetInvalidException or
                    ReaderWorkspace.ReaderSessionCapacityException) && !error.Data.Contains("ReaderAssetCleanupFailure")) ||
                    (error is InvalidDataException && candidate.CanRetryAfterInitializationFailure))
                {
                    if (!candidate.initialized && !candidate.CanRetryAfterInitializationFailure) throw;
                    if (!firstAttempt) continue;
                    await CloseAlternateAsync(name, candidate, cancellationToken, error).ConfigureAwait(false);
                }
            }
            return null;
        }

        private async Task CloseAlternateAsync(string name, ReaderResourceSession candidate, CancellationToken token, Exception? error = null)
        {
            if (!await candidate.BeginCloseAfterDrained().WaitAsync(token).ConfigureAwait(false))
                throw new IOException("备用读取空间的释放状态尚未确认。", error);
            alternates.Remove(name);
        }

        private static DataAnchor VerifyWriterLock(string dataPath, FileStream writerLock)
        {
            if (!writerLock.CanRead || !writerLock.CanWrite || writerLock.SafeFileHandle.IsInvalid || writerLock.SafeFileHandle.IsClosed)
                throw new IOException("Data writer lock is unavailable.");
            var heldLock = ReadIdentity(writerLock.SafeFileHandle, false);
            using var data = OpenHandle(LocalSourcePathPolicy.Validate(dataPath), false, true);
            var dataIdentity = ReadIdentity(data, true);
            // Open only the named child relative to the pinned directory and compare identities.
            using var namedLock = CreateRelative(data, "writer.lock", null, 0x00100080, 0x00200040, 1, share: ShareReadWrite);
            var childLock = ReadIdentity(namedLock, false);
            var volume = ReaderWorkspace.VolumeGuid(data);
            if (ReaderWorkspace.VolumeGuid(namedLock) != volume || ReaderWorkspace.VolumeGuid(writerLock.SafeFileHandle) != volume ||
                childLock != heldLock ||
                !StringComparer.Ordinal.Equals(Path.GetFileName(FinalPath(writerLock.SafeFileHandle)), "writer.lock") ||
                !StringComparer.Ordinal.Equals(Path.GetFileName(FinalPath(namedLock)), "writer.lock"))
                throw new IOException("Data writer lock does not belong to this directory.");
            return new DataAnchor(dataIdentity, volume);
        }

        // The Host must stop admission and drain every reader request before calling this.
        // Only true confirms release; a timeout, false or fault leaves ownership unresolved.
        internal Task<bool> BeginCloseAfterDrained()
        {
            lock (closeGate)
            {
                closing = true;
                if (!initialized)
                    return initializationUncertain
                        ? Task.FromException<bool>(initializationFailure ?? new IOException("Reader initialization is unresolved."))
                        : Task.FromResult(true);
                if (closeAttempt is null || (closeAttempt.IsCompletedSuccessfully && !closeAttempt.Result))
                {
                    closeAttempt = Task.Run(CloseCoreAsync);
                    _ = closeAttempt.ContinueWith(task => _ = task.Exception, CancellationToken.None,
                        TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                        TaskScheduler.Default);
                }
                // The Host retains this original task to observe its actual completion.
                return closeAttempt;
            }
        }

        private async Task<bool> CloseCoreAsync()
        {
            if (!await assets!.TryCloseAsync().ConfigureAwait(false)) return false;
            var alternateResults = await Task.WhenAll(alternates.Values.Select(candidate => candidate.BeginCloseAfterDrained()))
                .ConfigureAwait(false);
            if (!alternateResults.All(released => released)) return false;
            VerifyWriterLock(dataPath, writerLock);
            _ = workspace!.SessionsPath;
            // DeleteAfterWorker verifies identity and refuses any unexpected content.
            // A thrown cleanup attempt is retained and is never retried blindly.
            session!.DeleteAfterWorker();
            ConfirmSessionReleased();
            session!.Dispose();
            workspace!.Dispose();
            return true;
        }
    }
}
