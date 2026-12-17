using System.Security.Cryptography;
using Search.Application;
using Search.Contracts;
using Search.Infrastructure.Files;
using Search.Infrastructure.Reading.Filters;
using Search.Infrastructure.Runtime;
using Search.Infrastructure.WindowsSandbox;

namespace Search.Infrastructure.Reading;

public sealed partial class LocalContentReader
{
    internal Task<ContentReadSession> ReopenFilterApprovedAsync(ScanRequest frozen, ResultItem item,
        CancellationToken token)
    {
        ResultContentReadOptions.ValidateSelection(frozen, item);
        var expected = item.SelectedContentSource?.Filter ??
            throw new InvalidDataException("记录没有IFilter所选来源，不能切换读取器。");
        return OpenSelectedFilterAsync(item.Path, ResultContentReadOptions.From(frozen, item), token);
    }

    private Task<ContentReadSession> OpenSelectedFilterAsync(string path, TextReadOptions options, CancellationToken token)
    {
        FilterConfigurationContract.RequireAvailable(true);
        path = LocalSourcePathPolicy.Validate(path);
        var extension = Path.GetExtension(path);
        var intent = FilterReaderSelectionContract.Copy(options.FilterReaders);
        var expected = options.ExpectedFilter;
        if (expected is not null)
        {
            FilterContentIdentityContract.Validate(expected);
            if (!string.Equals(extension, expected.Extension, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("保存的IFilter类型与重开文件不符。");
        }
        var requested = intent?.Modules.SingleOrDefault(module =>
            string.Equals(module.Extension, extension, StringComparison.OrdinalIgnoreCase));
        if (intent is not null && requested is null || intent is null && expected is null)
            throw new InvalidDataException("没有明确选择此类型的IFilter模块。");
        var selection = CaptureApprovedFilterSelection(extension);
        var approved = selection.Module;
        if (requested is not null &&
            (!string.Equals(LocalSourcePathPolicy.Validate(requested.ModulePath), approved.ModulePath, StringComparison.OrdinalIgnoreCase) ||
             requested.FilterClass != approved.FilterClass || requested.ModuleSha256 != approved.ModuleSha256 ||
             requested.Architecture != approved.Architecture))
            throw new IOException("冻结的IFilter模块与当前批准不一致，未读取来源文件。");
        if (expected is not null && (approved.FilterClass != expected.FilterClass ||
            approved.ModuleSha256 != expected.ModuleSha256 || approved.Architecture != expected.Architecture))
            throw new IOException("保存的IFilter模块当前未获批准，未读取来源文件。");
        // Begin() rechecks this revision and exact module after capture. Revocation
        // cancels the admitted operation; no converter fallback is attempted.
        return OpenFilterApprovedAsync(path, options, selection, expected, token);
    }

    // Use the existing manifest-verified, immutable asset tree and the same Host
    // drain ownership. No unconfigured AppContext/path fallback is permitted.
    internal async Task<ReaderWorkerAssets> BorrowFilterWorkerAssetsAsync(WorkerReservation reservation, CancellationToken token)
    {
        var session = GetConfiguredReaderSessionForPurpose(ReaderAssetPurpose.FilterWorker, token)
            ?? throw new IOException("IFilter需要已配置的可信读取组件会话。");
        var root = await BorrowReaderAssetsAsync(session, reservation, ReaderAssetPurpose.FilterWorker, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return ReaderWorkerAssets.FromVerifiedStage(root, "ifilter-worker");
    }

    // Explicit private composition behind the closed feature gate. A saved result
    // may constrain the source but can never supply policy or activate a module.
    internal async Task<ContentReadSession> OpenFilterApprovedAsync(string path, TextReadOptions options,
        FrozenFilterSelection selection, FilterContentIdentity? expected, CancellationToken token)
    {
        using var admission = filterAuthority.Begin(selection);
        var policy = admission.Policy;
        path = LocalSourcePathPolicy.Validate(path);
        var extension = Path.GetExtension(path);
        if (!string.Equals(extension, selection.Module.Extension, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("文件类型与冻结的IFilter选择不一致。");
        _ = policy.Select(extension); // reject disabled/missing approval before touching source
        if (options.CompressedDocumentMode != CompressedDocumentReadMode.ExtractedText ||
            DocumentReaderSelection.IsDisabled(options.DocumentReaders, extension))
            throw new NotSupportedException("IFilter与停用读取器、Deep或原始部件选项冲突。");
        if (expected is not null) FilterContentIdentityContract.Validate(expected);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token, admission.Token);
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        var cancellation = deadline.Token;
        TrackedSourceLease? tracked = null; Exception? failure = null;
        try
        {
            cancellation.ThrowIfCancellationRequested();
            if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint |
                FileAttributes.Device | FileAttributes.Offline)) != 0)
                throw new IOException("IFilter来源必须为普通本机已驻留文件。");
            var before = SourceStamp.Read(path);
            if (before.Length > FilterWorkerContract.MaximumSourceBytes) throw new IOException("IFilter来源超过预算。");
            tracked = RegisterTrackedSource();
            var input = tracked.OpenRead(path);
            if (input.Length != before.Length) throw new IOException("IFilter来源大小已变化。");
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[65536]; long count = 0;
            while (true)
            {
                var taken = await sourceReads.ReadAsync(input, buffer, cancellation).ConfigureAwait(false);
                if (taken == 0) break;
                count = checked(count + taken);
                if (count > before.Length) throw new IOException("IFilter来源读取期间增长。");
                hash.AppendData(buffer, 0, taken); SourceReadWaitContext.ReportProgress();
            }
            if (count != before.Length || before != SourceStamp.Read(path)) throw new IOException("IFilter来源读取期间变化。");
            var request = policy.Request(extension, Convert.ToHexString(hash.GetHashAndReset()), count);
            if (expected is not null) FilterWorkerExecution.ValidateReopenRequest(expected, request);
            input.Position = 0;
            using var paced = new FilterPacedSource(input, sourceReads);
            var snapshot = await FilterWorkerExecution.ReadConfiguredSnapshotAsync(request, paced, this, scratchRoot,
                TimeSpan.FromMinutes(2), cancellation).ConfigureAwait(false);
            cancellation.ThrowIfCancellationRequested();
            if (before != SourceStamp.Read(path)) throw new IOException("IFilter来源在提取期间变化。");
            admission.Confirm();
            return snapshot.OpenSession(expected ?? snapshot.Identity);
        }
        catch (OperationCanceledException error) when (!token.IsCancellationRequested && admission.Token.IsCancellationRequested)
        { failure = new IOException("IFilter批准已撤销或配置已改变，读取已取消。", error); throw failure; }
        catch (OperationCanceledException error) when (!token.IsCancellationRequested && deadline.IsCancellationRequested)
        { failure = new TimeoutException("IFilter完整读取期限已到。", error); throw failure; }
        catch (Exception error) { failure = error; throw; }
        finally
        {
            if (tracked is not null)
                try { await tracked.DisposeAsync().ConfigureAwait(false); }
                catch (Exception cleanup) { ReaderFaultPolicy.ThrowReadCleanupFailure(failure, cleanup, token); throw; }
        }
    }

    private sealed class FilterPacedSource(Stream source, ISourceReadLimiter limiter) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => limiter.Read(source, buffer.AsSpan(offset, count), CancellationToken.None);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            limiter.ReadAsync(source, buffer, cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() => throw new NotSupportedException();
        // Disposing this adapter never closes the tracked source lease.
    }
}
