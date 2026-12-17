using Search.Infrastructure.Files;
using SharedLeaseDraft;

namespace Search.Infrastructure.Reading;

public sealed partial class LocalContentReader
{
    // Lazily borrows the product-verified immutable asset tree. No arbitrary executable,
    // AppContext fallback, download or install is accepted for the link worker.
    // The parent lease pins both the worker directory and its sibling runtime through process exit.
    internal SharedReaderLease CreateLinkedWorkerAssets() => new(async token =>
    {
        var session = GetConfiguredReaderSessionForPurpose(ReaderAssetPurpose.LinkWorker, token)
            ?? throw new IOException("链接读取需要已配置的可信组件会话。");
        var borrowed = await session.BorrowAsync(ReaderAssetPurpose.LinkWorker, token).ConfigureAwait(false);
        return new LinkedAssetLease(borrowed);
    });

    private sealed class LinkedAssetLease : IReaderAssetLease
    {
        private readonly SharedReaderLease.BorrowedLease parent;
        private bool released;
        internal LinkedAssetLease(SharedReaderLease.BorrowedLease parent) => this.parent = parent;
        public string Path
        {
            get
            {
                var root = parent.Path;
                var legacy = System.IO.Path.Combine(root, "link-worker");
                FileAttributes attributes;
                try { attributes = File.GetAttributes(legacy); }
                catch (IOException error) when (error is FileNotFoundException or DirectoryNotFoundException)
                {
                    // New packages share the verified executable with IFilter.
                    return System.IO.Path.Combine(root, "ifilter-worker");
                }
                if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != FileAttributes.Directory ||
                    LocalSourcePathPolicy.RequiresRecall(attributes))
                    throw new IOException("旧链接读取组件目录不可用。");
                return legacy;
            }
        }

        public bool TryRelease()
        {
            if (released) return true;
            parent.Dispose(); // On failure SharedReaderLease retains uncertainty, not a blind retry.
            released = true; return true;
        }
    }
}
