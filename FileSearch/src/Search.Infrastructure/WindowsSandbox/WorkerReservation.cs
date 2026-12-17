using System.Runtime.Versioning;
using Search.Infrastructure.Reading;
using SharedLeaseDraft;

namespace Search.Infrastructure.WindowsSandbox;

internal sealed class ReaderCapacityException() : IOException("读取暂时繁忙，请稍后重试。");

// A reservation stays registered while an owner may still have live workers or resources.
[SupportedOSPlatform("windows")]
internal sealed class WorkerReservation : IDisposable
{
    private static readonly object Gate = new();
    private static readonly WorkerReservation?[] Slots = new WorkerReservation?[2];
    private readonly object releaseGate = new();
    private SandboxProcess? owner;
    private bool released, ownerCleaned, stagingComplete;
    private string? stagingPath;
    private OwnedStaging? deferredStaging;
    private SharedReaderLease.BorrowedLease? assetBorrow;
    private object? assetLifetime;
    private bool assetReturnStarted;
    private Exception? assetReturnFailure;
    private bool assetAcquiring;
    private Exception? assetAcquisitionFailure;
    private object? readerOwner;

    private WorkerReservation(bool needsStaging, object? readerOwner)
    { stagingComplete = !needsStaging; this.readerOwner = readerOwner; }

    internal bool StagingCleanupAllowed
    {
        get { lock (Gate) return !released && (owner is null || owner.StagingCleanupAllowed); }
    }

    internal static WorkerReservation Acquire(bool needsStaging = false, object? readerOwner = null)
    {
        lock (Gate)
        {
            var index = Array.IndexOf(Slots, null);
            if (index < 0) throw new ReaderCapacityException();
            return Slots[index] = new WorkerReservation(needsStaging, readerOwner);
        }
    }

    internal static bool HasOutstanding(object readerOwner)
    {
        lock (Gate) return Slots.Any(slot => slot is not null && ReferenceEquals(slot.readerOwner, readerOwner));
    }

    internal static void RetryStagingAfterDrained(object readerOwner)
    {
        WorkerReservation?[] owned;
        lock (Gate) owned = Slots.Where(slot => ReferenceEquals(slot?.readerOwner, readerOwner) &&
            slot?.deferredStaging is not null).ToArray();
        foreach (var slot in owned) slot!.RetryDeferredStaging();
    }

    internal bool ReleaseConfirmed { get { lock (Gate) return released; } }
    internal string? AssetManifestSha256 { get { lock (Gate) return assetBorrow?.SourceManifestSha256; } }

    internal void Bind(SandboxProcess value)
    {
        lock (Gate)
        {
            if (released || owner is not null || assetReturnStarted || assetAcquiring || assetAcquisitionFailure is not null)
                throw new InvalidOperationException("读取资源已交接。");
            owner = value;
        }
    }

    internal void TrackStaging(string path)
    {
        lock (Gate)
        {
            if (released || stagingComplete || stagingPath is not null) throw new InvalidOperationException("读取目录归属不一致。");
            stagingPath = path;
        }
    }

    // The reader retains lifetime independently while its initialization task settles.
    internal async Task<string> AcquireAssetAsync(object lifetime,
        Func<CancellationToken, Task<SharedReaderLease.BorrowedLease>> acquire, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(lifetime);
        ArgumentNullException.ThrowIfNull(acquire);
        lock (Gate)
        {
            if (released || owner is not null || stagingComplete || assetBorrow is not null || assetReturnStarted || assetAcquiring || assetLifetime is not null)
                throw new InvalidOperationException("读取组件资源已交接。");
            assetLifetime = lifetime;
            assetAcquiring = true;
        }
        SharedReaderLease.BorrowedLease? borrowed = null;
        try
        {
            borrowed = await acquire(cancellationToken).ConfigureAwait(false) ?? throw new InvalidOperationException("读取组件借用未返回。");
            lock (Gate)
            {
                assetBorrow = borrowed;
                if (released || owner is not null || stagingComplete || !assetAcquiring)
                    throw new InvalidOperationException("读取组件借用归属发生变化。");
                var path = borrowed.Path;
                borrowed.TransferTo(this);
                assetAcquiring = false;
                return path;
            }
        }
        catch (Exception error)
        {
            lock (Gate)
            {
                assetAcquiring = false;
                if (borrowed is null) assetLifetime = null;
                else { assetBorrow = borrowed; assetAcquisitionFailure = error; }
            }
            if (borrowed is null)
            {
                try { TryRelease(); }
                catch (Exception cleanup)
                {
                    Search.Infrastructure.Runtime.ReaderFaultPolicy.ThrowReadCleanupFailure(error, cleanup, cancellationToken);
                    throw;
                }
            }
            throw;
        }
    }

    internal void CompleteStaging(bool complete)
    {
        lock (Gate)
        {
            if (released || stagingComplete) throw new InvalidOperationException("读取目录已交接。");
            if (complete) { stagingComplete = true; stagingPath = null; deferredStaging = null; }
        }
        TryRelease();
    }

    internal void DeferStaging(OwnedStaging staging)
    {
        lock (Gate)
        {
            if (released || stagingComplete || deferredStaging is not null || owner is not null && !ownerCleaned)
                throw new InvalidOperationException("读取目录归属不一致。");
            deferredStaging = staging;
        }
    }

    private void RetryDeferredStaging()
    {
        lock (releaseGate)
        {
            OwnedStaging? staging;
            lock (Gate) staging = deferredStaging;
            if (staging is null || !staging.TryDeleteAfterWorker()) return;
            staging.Dispose();
            CompleteStaging(true);
        }
    }

    internal void OwnerCleaned(SandboxProcess value)
    {
        lock (Gate)
        {
            if (released || !ReferenceEquals(owner, value)) throw new InvalidOperationException("读取资源归属不一致。");
            ownerCleaned = true;
        }
        TryRelease();
    }

    public void Dispose()
    {
        TryRelease();
    }

    private void TryRelease()
    {
        lock (releaseGate)
        {
            SharedReaderLease.BorrowedLease? returning;
            lock (Gate)
            {
                if (released || assetAcquiring || !stagingComplete || owner is not null && !ownerCleaned) return;
                if (assetAcquisitionFailure is not null)
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(assetAcquisitionFailure).Throw();
                if (assetReturnFailure is not null)
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(assetReturnFailure).Throw();
                if (assetReturnStarted) return; // Reentrant return cannot release the slot early.
                if (Array.IndexOf(Slots, this) < 0) throw new InvalidOperationException("读取资源记录不存在。");
                returning = assetBorrow;
                if (returning is null) { ReleaseSlot(); return; }
                assetReturnStarted = true;
            }
            try { returning.ReturnFrom(this); }
            catch (Exception error)
            {
                lock (Gate) assetReturnFailure = error;
                throw;
            }
            lock (Gate)
            {
                if (!stagingComplete || owner is not null && !ownerCleaned)
                {
                    assetReturnFailure = new InvalidOperationException("读取组件释放期间归属发生变化。");
                    throw assetReturnFailure;
                }
                assetBorrow = null;
                assetLifetime = null;
                ReleaseSlot();
            }
        }
    }

    private void ReleaseSlot()
    {
        var index = Array.IndexOf(Slots, this);
        if (index < 0) throw new InvalidOperationException("读取资源记录不存在。");
        Slots[index] = null;
        owner = null;
        readerOwner = null;
        released = true;
    }
}
