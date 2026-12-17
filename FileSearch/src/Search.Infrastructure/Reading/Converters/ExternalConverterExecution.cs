using System.Runtime.ExceptionServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Text;
using Search.Contracts;
using Search.Infrastructure.Files;
using Search.Infrastructure.Runtime;
using Search.Infrastructure.WindowsSandbox;
using SharedLeaseDraft;

namespace Search.Infrastructure.Reading.Converters;

internal sealed record ExternalConverterOutput(string Text, string PlanSha256, string SourceSha256,
    long SourceBytes, string OutputSha256, string Extension, string AssetManifestSha256)
{
    internal ConverterContentIdentity Identity => new(1, Extension, PlanSha256, AssetManifestSha256, SourceSha256, SourceBytes, OutputSha256);
}

// No public caller. A later authority must independently approve the exact plan
// and supply its verified immutable asset lease; hashes alone are not consent.
[SupportedOSPlatform("windows")]
internal static class ExternalConverterExecution
{
    internal static Task<ExternalConverterOutput> ReadApprovedAsync(ConverterPolicyAuthority.Admission admission,
        Stream pacedSource, long sourceBytes, string sourceSha256, SharedReaderLease trustedAssets,
        object readerOwner, string scratchRoot, CancellationToken token, ConverterContentIdentity? expected = null)
    {
        ArgumentNullException.ThrowIfNull(trustedAssets);
        return ReadCoreAsync(admission, pacedSource, sourceBytes, sourceSha256, readerOwner, scratchRoot,
            (reservation, cancellation) => reservation.AcquireAssetAsync(trustedAssets, trustedAssets.BorrowAsync, cancellation), token, expected);
    }
    internal static Task<ExternalConverterOutput> ReadConfiguredAsync(ConverterPolicyAuthority.Admission admission,
        Stream pacedSource, long sourceBytes, string sourceSha256, LocalContentReader reader, string scratchRoot,
        CancellationToken token, ConverterContentIdentity? expected = null) =>
        ReadCoreAsync(admission, pacedSource, sourceBytes, sourceSha256, reader, scratchRoot, reader.BorrowConverterAssetsAsync, token, expected);

    private static async Task<ExternalConverterOutput> ReadCoreAsync(ConverterPolicyAuthority.Admission admission,
        Stream pacedSource, long sourceBytes, string sourceSha256, object readerOwner, string scratchRoot,
        Func<WorkerReservation, CancellationToken, Task<string>> acquireAssets, CancellationToken token, ConverterContentIdentity? expected)
    {
        ArgumentNullException.ThrowIfNull(admission);
        admission.Claim();
        var plan = admission.Plan;
        if (expected is not null) ValidateReopen(expected, plan, sourceBytes, sourceSha256);
        if (!ExternalConverterContract.Available) throw new NotSupportedException("外部转换器执行尚未开放。");
        ArgumentNullException.ThrowIfNull(pacedSource); ArgumentNullException.ThrowIfNull(acquireAssets);
        ArgumentNullException.ThrowIfNull(readerOwner);
        if (!pacedSource.CanRead || sourceBytes is < 0 or > ExternalConverterContract.MaximumSourceBytes ||
            sourceSha256 is not { Length: 64 } || sourceSha256.Any(c => c is not (>= '0' and <= '9' or >= 'A' and <= 'F')))
            throw new ArgumentException("转换器来源身份无效。");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token, admission.Token);
        deadline.CancelAfter(ExternalConverterContract.MaximumDuration);
        var cancellation = deadline.Token;
        WorkerReservation? reservation = null; SandboxProcess? sandbox = null;
        ExternalConverterOutput? result = null; Exception? failure = null, cleanupFailure = null;
        try
        {
            reservation = WorkerReservation.Acquire(needsStaging: true, readerOwner: readerOwner);
            var assets = LocalSourcePathPolicy.Validate(await acquireAssets(reservation, cancellation).ConfigureAwait(false));
            // The borrowed tree pins every dependency; check the approved manifest
            // identity, not just the executable hash or a caller-provided folder.
            VerifyManifest(assets, plan.AssetManifestSha256);
            var executable = LocalSourcePathPolicy.Validate(Path.Combine(assets, plan.Executable.Replace('/', Path.DirectorySeparatorChar)));
            if (!executable.StartsWith(assets.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new IOException("转换器程序不在可信资产树内。");
            RequireOrdinary(executable);
            sandbox = new SandboxProcess(scratchRoot, reservation, restrictChildProcesses: true);
            sandbox.Grant(assets, FileSystemRights.ReadAndExecute, directory: true);
            var input = Path.Combine(sandbox.ScratchDirectory, "input" + plan.Extension);
            var output = Path.Combine(sandbox.ScratchDirectory, "result.txt");
            await CopyInputAsync(pacedSource, input, sourceBytes, sourceSha256, cancellation).ConfigureAwait(false);
            using var inputPin = new FileStream(input, FileMode.Open, FileAccess.Read, FileShare.Read);
            var arguments = ExternalConverterContract.BindArguments(plan, input, output, assets);
            var outcome = await ConverterScratchBudget.RunAsync(sandbox, executable, arguments, input, sourceBytes,
                output, cancellation).ConfigureAwait(false);
            if (!sandbox.WorkerExitConfirmed || outcome.ExitCode != 0 || outcome.Failure is not null)
                throw new IOException("外部转换器失败或退出未确认，未发布部分文字。");
            cancellation.ThrowIfCancellationRequested();
            var bytes = ReadOutput(output);
            result = new(DecodeOutput(bytes), ExternalConverterContract.Digest(plan), sourceSha256, sourceBytes,
                Convert.ToHexString(SHA256.HashData(bytes)), plan.Extension, plan.AssetManifestSha256);
            ConverterContentIdentityContract.Validate(result.Identity);
        }
        catch (OperationCanceledException error) when (!token.IsCancellationRequested && admission.Token.IsCancellationRequested)
        { failure = new IOException("转换器批准已撤销，执行已取消。", error); }
        catch (OperationCanceledException error) when (!token.IsCancellationRequested && deadline.IsCancellationRequested)
        { failure = new TimeoutException("外部转换器完整读取期限已到。", error); }
        catch (Exception error) { failure = error; }
        finally
        {
            void Record(Exception error) => cleanupFailure = cleanupFailure is null ? error : new AggregateException(cleanupFailure, error);
            try { sandbox?.Dispose(); } catch (Exception error) { Record(error); }
            try { reservation?.CompleteStaging(true); } catch (Exception error) { Record(error); }
            try { reservation?.Dispose(); } catch (Exception error) { Record(error); }
            if (reservation is not null && !reservation.ReleaseConfirmed)
                Record(new IOException("转换器资源释放未确认，保留资产租约且不发布结果。"));
        }
        if (cleanupFailure is not null)
        {
            ReaderFaultPolicy.ThrowReadCleanupFailure(failure, cleanupFailure, token);
            ExceptionDispatchInfo.Capture(cleanupFailure).Throw();
        }
        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
        token.ThrowIfCancellationRequested();
        admission.Confirm();
        if (expected is not null && result?.Identity != expected)
            throw new IOException("重开的转换器输出与历史身份不一致，不发布旧布局结果。");
        if (deadline.IsCancellationRequested) throw new TimeoutException("外部转换器完整读取期限已到。");
        return result ?? throw new IOException("转换器没有返回文字。");
    }

    internal static void ValidateReopen(ConverterContentIdentity expected, ExternalConverterPlan approved,
        long sourceBytes, string sourceSha256)
    {
        ConverterContentIdentityContract.Validate(expected);
        var plan = ExternalConverterContract.Copy(approved);
        if (expected.Extension != plan.Extension || expected.PlanSha256 != ExternalConverterContract.Digest(plan) ||
            expected.AssetManifestSha256 != plan.AssetManifestSha256 || expected.SourceBytes != sourceBytes || expected.SourceSha256 != sourceSha256)
            throw new IOException("历史转换器来源不匹配当前批准计划或原始文件，未执行。");
    }

    private static void VerifyManifest(string assets, string expected)
    {
        var path = LocalSourcePathPolicy.Validate(Path.Combine(assets, "file-manifest.json")); RequireOrdinary(path);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length is < 1 or > 4 * 1024 * 1024) throw new IOException("转换器资产清单预算无效。");
        var bytes = new byte[(int)stream.Length]; stream.ReadExactly(bytes);
        if (stream.ReadByte() != -1 || Convert.ToHexString(SHA256.HashData(bytes)) != expected)
            throw new IOException("转换器资产清单与批准身份不符。");
    }

    private static async Task CopyInputAsync(Stream source, string path, long length, string expected, CancellationToken token)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true);
        var buffer = new byte[65536]; long copied = 0;
        while (copied < length)
        {
            var count = await source.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, length - copied)), token).ConfigureAwait(false);
            if (count == 0) throw new IOException("转换器来源提前结束。");
            hash.AppendData(buffer, 0, count); await output.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false); copied += count;
        }
        if (await source.ReadAsync(buffer.AsMemory(0, 1), token).ConfigureAwait(false) != 0 || Convert.ToHexString(hash.GetHashAndReset()) != expected)
            throw new IOException("转换器来源大小或摘要改变。");
        output.Flush(true);
    }

    private static byte[] ReadOutput(string path)
    {
        path = LocalSourcePathPolicy.Validate(path); RequireOrdinary(path);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length > ExternalConverterContract.MaximumOutputBytes) throw new IOException("转换文字超过预算。");
        var bytes = new byte[(int)stream.Length]; stream.ReadExactly(bytes);
        if (stream.ReadByte() != -1) throw new IOException("转换文字读取期间变化。");
        return bytes;
    }
    internal static string DecodeOutput(byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        if (bytes.Length > ExternalConverterContract.MaximumOutputBytes) throw new IOException("转换文字超过预算。");
        ReadOnlySpan<byte> content = bytes;
        if (content.StartsWith(new byte[] { 0xef, 0xbb, 0xbf })) content = content[3..];
        string text;
        try { text = new UTF8Encoding(false, true).GetString(content); }
        catch (DecoderFallbackException error) { throw new InvalidDataException("转换器必须输出严格UTF-8文字，不猜测编码。", error); }
        if (text.Any(c => char.IsControl(c) && c is not ('\t' or '\r' or '\n')))
            throw new InvalidDataException("转换输出含二进制控制字符，未作为文字搜索。");
        return text;
    }
    private static void RequireOrdinary(string path)
    {
        if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device | FileAttributes.Offline)) != 0)
            throw new IOException("转换器资产或结果必须为普通已驻留文件。");
    }
}
