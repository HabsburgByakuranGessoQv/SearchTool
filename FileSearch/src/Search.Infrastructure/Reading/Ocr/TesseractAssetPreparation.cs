using System.Security.Cryptography;

namespace Search.Infrastructure.Reading.Ocr;

// Bytes matching an expected manifest are not a trusted product release. This
// object deliberately exposes no executable path, process launcher or invocation
// token. A future publisher must establish release trust and pin/reverify output
// bytes before execution. It must not cast this preparation result as authority.
internal sealed class TesseractAssetPreparation(OwnedStaging session) : IDisposable
{
    private OwnedStaging.OwnedAssetStage? stage;
    private bool attempted, disposed;
    internal bool Prepared { get; private set; }
    internal string? ManifestFingerprint { get; private set; }
    internal bool HasRetainedStage => stage?.Unresolved == true;
    internal string? RetainedStagePath { get; private set; }

    internal async Task PrepareAsync(string source, TesseractDeployment deployment, CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (attempted) throw new InvalidOperationException("OCR资产准备实例不能重复使用；未知残留必须先核对。");
        ArgumentNullException.ThrowIfNull(deployment);
        token.ThrowIfCancellationRequested(); attempted = true;
        try
        {
            // Admit all files before creating any destination. Sources stay open
            // without write/delete sharing until every byte has been checked.
            using var sources = TesseractSourceLease.Open(source, deployment, token);
            stage = new OwnedStaging.OwnedAssetStage(session);
            stage.Create(path => RetainedStagePath = path, () => { });
            foreach (var asset in deployment.Assets)
            {
                token.ThrowIfCancellationRequested();
                var input = sources.Read(asset.Name);
                await stage.WriteAsync(asset.Name, output => CopyVerifiedAsync(input, output, asset, token)).ConfigureAwait(false);
            }
            token.ThrowIfCancellationRequested();
            ManifestFingerprint = deployment.Fingerprint;
            Prepared = true;
        }
        catch (Exception error)
        {
            Prepared = false; ManifestFingerprint = null;
            try { Cleanup(); }
            catch (Exception cleanup) { throw new AggregateException("OCR准备失败且残留清理未确认；不得加载或删除未知对象。", error, cleanup); }
            throw;
        }
    }

    // Independently testable byte-copy boundary. No seek/length trust, no unbounded
    // ReadToEnd, no execution, and EOF is checked even after the expected byte count.
    internal static async Task CopyVerifiedAsync(Stream input, Stream output, OcrAsset asset, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(input); ArgumentNullException.ThrowIfNull(output); ArgumentNullException.ThrowIfNull(asset);
        if (!input.CanRead || !output.CanWrite || asset.Bytes is < 1 or > TesseractDeployment.MaximumTotalBytes || !TesseractDeployment.Hash(asset.Sha256))
            throw new ArgumentException("OCR资产复制边界无效。");
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[65536]; long copied = 0;
        try
        {
            while (copied < asset.Bytes)
            {
                token.ThrowIfCancellationRequested();
                var count = (int)Math.Min(buffer.Length, asset.Bytes - copied);
                var read = await input.ReadAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
                if (read == 0) throw new InvalidDataException("OCR资产早于清单长度结束。");
                hash.AppendData(buffer, 0, read);
                await output.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
                copied += read;
            }
            if (await input.ReadAsync(buffer.AsMemory(0, 1), token).ConfigureAwait(false) != 0)
                throw new InvalidDataException("OCR资产超过清单长度。");
            var actual = hash.GetHashAndReset(); var expected = Convert.FromHexString(asset.Sha256);
            if (!CryptographicOperations.FixedTimeEquals(actual, expected)) throw new InvalidDataException("OCR资产摘要与预期清单不同。");
            await output.FlushAsync(token).ConfigureAwait(false);
        }
        finally { CryptographicOperations.ZeroMemory(buffer); }
    }

    private void Cleanup()
    {
        if (stage is null) return;
        if (!stage.CanCleanup)
        {
            if (stage.Unresolved) throw new IOException("OCR暂存身份不确定，已保留，不能按路径递归删除。");
            stage = null; RetainedStagePath = null; return;
        }
        stage.Cleanup(); stage = null; RetainedStagePath = null;
    }
    public void Dispose()
    {
        if (disposed) return;
        Prepared = false; ManifestFingerprint = null;
        Cleanup(); disposed = true;
    }
}
