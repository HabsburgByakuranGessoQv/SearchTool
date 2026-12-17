using ReaderAssetCachePrototype;
using SharedLeaseDraft;

// The shared reader owns the verified cache lease.
[System.Runtime.Versioning.SupportedOSPlatform("windows")]
internal sealed class RealAssetAdapter(ReaderAssetCache.AssetLease lease) : IReaderAssetLease
{
    public string Path => lease.Path;
    public string? SourceManifestSha256 => lease.SourceManifestSha256;
    public bool TryRelease() => lease.TryRelease();
}
