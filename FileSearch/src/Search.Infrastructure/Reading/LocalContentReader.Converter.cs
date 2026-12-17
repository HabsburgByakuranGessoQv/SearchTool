using System.Security.Cryptography;
using Search.Application;
using Search.Contracts;
using Search.Infrastructure.Files;
using Search.Infrastructure.Reading.Converters;
using Search.Infrastructure.Runtime;
using Search.Infrastructure.WindowsSandbox;

namespace Search.Infrastructure.Reading;

public sealed partial class LocalContentReader
{
    private Task<ContentReadSession> OpenSelectedConverterAsync(string path, TextReadOptions options, CancellationToken token)
    {
        if (!ExternalConverterContract.Available) throw new NotSupportedException("转换器执行尚未开放。");
        path = LocalSourcePathPolicy.Validate(path);
        var extension = Path.GetExtension(path);
        var selection = ConverterReaderSelectionContract.Copy(options.ConverterReaders);
        var expected = options.ExpectedConverter;
        if (expected is not null)
        {
            ConverterContentIdentityContract.Validate(expected);
            if (!string.Equals(extension, expected.Extension, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("转换器重开后缀与保存身份不符。");
        }
        var plan = selection?.Plans.SingleOrDefault(value => string.Equals(value.Extension, extension, StringComparison.OrdinalIgnoreCase));
        if (selection is not null && plan is null || selection is null && expected is null)
            throw new InvalidDataException("没有明确选择此类型的转换器。");
        if (plan is null)
        {
            lock (converterConfigurationGate)
            {
                _ = GetConverterConfigurationStore();
                plan = converterAuthority.CopyCurrentPlan(converterAuthority.Capture(extension));
            }
        }
        if (expected is not null) ExternalConverterExecution.ValidateReopen(expected, plan, expected.SourceBytes, expected.SourceSha256);
        return OpenConverterApprovedAsync(path, options, plan, expected, token);
    }

    internal Task<ContentReadSession> ReopenConverterApprovedAsync(ScanRequest frozen, ResultItem item, CancellationToken token)
    {
        ResultContentReadOptions.ValidateSelection(frozen, item);
        var expected = item.SelectedContentSource?.Converter ?? throw new InvalidDataException("记录没有外部转换器来源身份。");
        if (!ExternalConverterContract.Available) throw new NotSupportedException("转换器重开尚未开放。");
        ExternalConverterPlan plan;
        lock (converterConfigurationGate)
        {
            _ = GetConverterConfigurationStore();
            plan = converterAuthority.CopyCurrentPlan(converterAuthority.Capture(expected.Extension));
        }
        // Historical evidence constrains current approval; it never supplies a
        // program or automatically recreates permission after process restart.
        ExternalConverterExecution.ValidateReopen(expected, plan, expected.SourceBytes, expected.SourceSha256);
        return OpenConverterApprovedAsync(item.Path, TextReadOptions.From(frozen), plan, expected, token);
    }

    internal async Task<string> BorrowConverterAssetsAsync(WorkerReservation reservation, CancellationToken token)
    {
        var session = GetConfiguredReaderSessionForPurpose(ReaderAssetPurpose.Converter, token)
            ?? throw new IOException("转换器需要Host已验证的固定资产会话。");
        // Only the already verified product asset tree, never a plan-supplied path.
        // Missing/unapproved converters are not installed or copied by this method.
        return await BorrowReaderAssetsAsync(session, reservation, ReaderAssetPurpose.Converter, token).ConfigureAwait(false);
    }

    internal async Task<ContentReadSession> OpenConverterApprovedAsync(string path, TextReadOptions options,
        ExternalConverterPlan requested, ConverterContentIdentity? expected, CancellationToken token)
    {
        if (!ExternalConverterContract.Available) throw new NotSupportedException("外部转换器执行尚未开放。");
        var plan = ExternalConverterContract.Copy(requested);
        path = LocalSourcePathPolicy.Validate(path);
        var extension = Path.GetExtension(path);
        if (!string.Equals(extension, plan.Extension, StringComparison.OrdinalIgnoreCase) ||
            options.CompressedDocumentMode != CompressedDocumentReadMode.ExtractedText || options.FilterReaders is not null ||
            options.ExpectedFilter is not null || DocumentReaderSelection.IsDisabled(options.DocumentReaders, extension))
            throw new InvalidOperationException("转换器选择与文件类型或读取路线不符。");
        if (expected is not null) ConverterContentIdentityContract.Validate(expected);
        FrozenConverterSelection selection;
        lock (converterConfigurationGate)
        {
            _ = GetConverterConfigurationStore();
            selection = converterAuthority.Capture(extension);
        }
        using var admission = AdmitConverter(selection, plan); // rechecks revision and complete plan
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token, admission.Token);
        deadline.CancelAfter(ExternalConverterContract.MaximumDuration);
        var cancellation = deadline.Token;
        TrackedSourceLease? tracked = null; Exception? failure = null;
        try
        {
            cancellation.ThrowIfCancellationRequested();
            if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device | FileAttributes.Offline)) != 0)
                throw new IOException("转换器来源必须为普通本机已驻留文件。");
            var before = SourceStamp.Read(path);
            if (before.Length > ExternalConverterContract.MaximumSourceBytes) throw new IOException("转换器来源超过预算。");
            tracked = RegisterTrackedSource();
            var input = tracked.OpenRead(path);
            if (input.Length != before.Length) throw new IOException("转换器来源大小变化。");
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[65536]; long count = 0;
            while (true)
            {
                var taken = await sourceReads.ReadAsync(input, buffer, cancellation).ConfigureAwait(false);
                if (taken == 0) break;
                count = checked(count + taken);
                if (count > before.Length) throw new IOException("转换器来源读取期间增长。");
                hash.AppendData(buffer, 0, taken); SourceReadWaitContext.ReportProgress();
            }
            if (count != before.Length || before != SourceStamp.Read(path)) throw new IOException("转换器来源读取期间变化。");
            var sourceHash = Convert.ToHexString(hash.GetHashAndReset());
            if (expected is not null) ExternalConverterExecution.ValidateReopen(expected, plan, count, sourceHash);
            input.Position = 0;
            using var paced = new ConverterPacedSource(input, sourceReads);
            var output = await ExternalConverterExecution.ReadConfiguredAsync(admission, paced, count, sourceHash,
                this, scratchRoot, cancellation, expected).ConfigureAwait(false);
            cancellation.ThrowIfCancellationRequested();
            if (before != SourceStamp.Read(path)) throw new IOException("转换器来源在提取期间变化。");
            admission.Confirm();
            return ConverterTextSnapshot.Create(output).OpenSession(expected ?? output.Identity);
        }
        catch (OperationCanceledException error) when (!token.IsCancellationRequested && admission.Token.IsCancellationRequested)
        { failure = new IOException("转换器批准已撤销，读取取消。", error); throw failure; }
        catch (OperationCanceledException error) when (!token.IsCancellationRequested && deadline.IsCancellationRequested)
        { failure = new TimeoutException("转换器完整来源读取期限已到。", error); throw failure; }
        catch (Exception error) { failure = error; throw; }
        finally
        {
            if (tracked is not null)
                try { await tracked.DisposeAsync().ConfigureAwait(false); }
                catch (Exception cleanup) { ReaderFaultPolicy.ThrowReadCleanupFailure(failure, cleanup, token); throw; }
        }
    }

    private sealed class ConverterPacedSource(Stream source, ISourceReadLimiter limiter) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => limiter.Read(source, buffer.AsSpan(offset, count), CancellationToken.None);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => limiter.ReadAsync(source, buffer, cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() => throw new NotSupportedException();
    }
}
