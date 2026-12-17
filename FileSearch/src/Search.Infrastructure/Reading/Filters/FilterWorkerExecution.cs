using System.Runtime.ExceptionServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Search.Contracts;
using Search.Infrastructure.Files;
using Search.Infrastructure.Runtime;
using Search.Infrastructure.WindowsSandbox;
using SharedLeaseDraft;

namespace Search.Infrastructure.Reading.Filters;

// Internal composition only. The caller must supply independently approved module
// identity and a product-trusted, immutable worker asset lease. Neither observed
// registry data nor a caller-supplied hash grants that approval. No public scan route.
[SupportedOSPlatform("windows")]
internal static class FilterWorkerExecution
{
    // The saved identity is not a module path or approval. Reopen requires a fresh
    // independently approved request/asset lease and compares before any execution.
    internal static async Task<Search.Application.ContentReadSession> ReopenApprovedAsync(
        FilterContentIdentity expected, FilterWorkerRequest approvedRequest, Stream pacedSource,
        SharedReaderLease workerAssets, string scratchRoot, TimeSpan timeout, CancellationToken token)
    {
        ValidateReopenRequest(expected, approvedRequest);
        var snapshot = await ReadSnapshotApprovedAsync(approvedRequest, pacedSource, workerAssets,
            scratchRoot, timeout, token).ConfigureAwait(false);
        return snapshot.OpenSession(expected); // includes the regenerated output digest
    }

    internal static void ValidateReopenRequest(FilterContentIdentity expected, FilterWorkerRequest approvedRequest)
    {
        FilterContentIdentityContract.Validate(expected);
        FilterWorkerContract.Validate(approvedRequest);
        if (expected.WorkerFormat != approvedRequest.Format || expected.FilterClass != approvedRequest.FilterClass ||
            expected.ModuleSha256 != approvedRequest.ModuleSha256 || expected.Architecture != approvedRequest.Architecture ||
            expected.SourceSha256 != approvedRequest.SourceSha256 || expected.SourceBytes != approvedRequest.SourceBytes ||
            !string.Equals(expected.Extension, approvedRequest.Extension, StringComparison.OrdinalIgnoreCase))
            throw new IOException("保存的IFilter来源与当前获批模块或输入不一致，未执行其他读取器。");
    }

    internal static async Task<FilterTextSnapshot> ReadSnapshotApprovedAsync(FilterWorkerRequest request,
        Stream pacedSource, SharedReaderLease workerAssets, string scratchRoot, TimeSpan timeout, CancellationToken token)
    {
        var response = await ReadApprovedAsync(request, pacedSource, workerAssets, scratchRoot, timeout, token).ConfigureAwait(false);
        return FilterTextSnapshot.Create(request, response, token);
    }

    internal static Task<FilterWorkerResponse> ReadApprovedAsync(FilterWorkerRequest request,
        Stream pacedSource, SharedReaderLease workerAssets, string scratchRoot, TimeSpan timeout, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(workerAssets);
        return ReadCoreAsync(request, pacedSource, new object(),
            async (reservation, cancellation) => ReaderWorkerAssets.Standalone(
                await reservation.AcquireAssetAsync(workerAssets, workerAssets.BorrowAsync, cancellation).ConfigureAwait(false)),
            scratchRoot, timeout, token);
    }

    internal static async Task<FilterTextSnapshot> ReadConfiguredSnapshotAsync(FilterWorkerRequest request,
        Stream pacedSource, LocalContentReader reader, string scratchRoot, TimeSpan timeout, CancellationToken token)
    {
        var response = await ReadCoreAsync(request, pacedSource, reader, reader.BorrowFilterWorkerAssetsAsync,
            scratchRoot, timeout, token).ConfigureAwait(false);
        return FilterTextSnapshot.Create(request, response, token);
    }

    private static async Task<FilterWorkerResponse> ReadCoreAsync(FilterWorkerRequest request,
        Stream pacedSource, object owner, Func<WorkerReservation, CancellationToken, Task<ReaderWorkerAssets>> acquireAssets,
        string scratchRoot, TimeSpan timeout, CancellationToken token)
    {
        FilterWorkerContract.Validate(request);
        ArgumentNullException.ThrowIfNull(pacedSource); ArgumentNullException.ThrowIfNull(acquireAssets);
        if (!pacedSource.CanRead || timeout <= TimeSpan.Zero || timeout > TimeSpan.FromMinutes(2))
            throw new ArgumentException("IFilter源流或执行期限无效。");
        token.ThrowIfCancellationRequested();
        var userToken = token;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(timeout);
        token = deadline.Token;
        WorkerReservation? reservation = null; SandboxProcess? sandbox = null;
        FilterWorkerResponse? result = null; Exception? failure = null, cleanupFailure = null;
        try
        {
            reservation = WorkerReservation.Acquire(needsStaging: true, readerOwner: owner);
            var assets = await acquireAssets(reservation, token).ConfigureAwait(false);
            var executable = LocalSourcePathPolicy.Validate(Path.Combine(assets.Directory, "Search.Worker.exe"));
            sandbox = new SandboxProcess(scratchRoot, reservation, restrictChildProcesses: true);
            assets.GrantTo(sandbox);
            var inputPath = LocalSourcePathPolicy.Validate(Path.Combine(sandbox.ScratchDirectory, "input" + request.Extension.ToLowerInvariant()));
            await CopySourceAsync(pacedSource, inputPath, request, token).ConfigureAwait(false);
            // These handles prevent the worker from replacing or modifying its input
            // and request. No handle/path to the original file enters the sandbox.
            using var inputPin = new FileStream(inputPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            var requestPath = LocalSourcePathPolicy.Validate(Path.Combine(sandbox.ScratchDirectory, "request.json"));
            using (var output = new FileStream(requestPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                await JsonSerializer.SerializeAsync(output, request, Protocol.Json, token).ConfigureAwait(false);
                output.Flush(true);
                if (output.Length > FilterWorkerContract.MaximumRequestBytes) throw new IOException("IFilter请求超出预算。");
            }
            using var requestPin = new FileStream(requestPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            var resultPath = LocalSourcePathPolicy.Validate(Path.Combine(sandbox.ScratchDirectory, "result.json"));
            var outcome = await sandbox.RunCleanAsync(executable, ["ifilter"], resultPath, timeout, token,
                FilterWorkerContract.MaximumOutputBytes).ConfigureAwait(false);
            if (!sandbox.WorkerExitConfirmed) throw new IOException("IFilter进程退出尚未确认。");
            if (outcome.ExitCode != 0 || outcome.Failure is not null)
                throw new IOException("IFilter未完成读取：" + (outcome.Failure ?? "工作进程失败"));
            token.ThrowIfCancellationRequested();
            result = ReadResponse(resultPath, request);
        }
        catch (OperationCanceledException error) when (!userToken.IsCancellationRequested && deadline.IsCancellationRequested)
        { failure = new TimeoutException("IFilter读取总期限已到。", error); }
        catch (Exception error) { failure = error; }
        finally
        {
            void Record(Exception error) => cleanupFailure = cleanupFailure is null ? error : new AggregateException(cleanupFailure, error);
            try { sandbox?.Dispose(); } catch (Exception error) { Record(error); }
            // All staging belongs to SandboxProcess; its retained ownership still
            // blocks release when worker exit or directory cleanup is uncertain.
            try { reservation?.CompleteStaging(true); } catch (Exception error) { Record(error); }
            try { reservation?.Dispose(); } catch (Exception error) { Record(error); }
            if (reservation is not null && !reservation.ReleaseConfirmed)
                Record(new IOException("IFilter资源释放尚未确认，保留组件租约，不发布读取结果。"));
        }
        if (cleanupFailure is not null)
        {
            ReaderFaultPolicy.ThrowReadCleanupFailure(failure, cleanupFailure, token);
            ExceptionDispatchInfo.Capture(cleanupFailure).Throw();
        }
        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
        if (!userToken.IsCancellationRequested && deadline.IsCancellationRequested)
            throw new TimeoutException("IFilter读取总期限已到。");
        token.ThrowIfCancellationRequested();
        return result ?? throw new IOException("IFilter未返回结果。");
    }

    private static async Task CopySourceAsync(Stream source, string target, FilterWorkerRequest request, CancellationToken token)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true);
        var buffer = new byte[65536]; long copied = 0;
        while (copied < request.SourceBytes)
        {
            var count = await source.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, request.SourceBytes - copied)), token).ConfigureAwait(false);
            if (count == 0) throw new IOException("IFilter源流提前结束。");
            hash.AppendData(buffer, 0, count);
            await output.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false); copied += count;
        }
        if (await source.ReadAsync(buffer.AsMemory(0, 1), token).ConfigureAwait(false) != 0 ||
            Convert.ToHexString(hash.GetHashAndReset()) != request.SourceSha256)
            throw new IOException("IFilter源流大小或摘要与冻结身份不一致。");
        output.Flush(true);
    }

    internal static FilterWorkerResponse ReadResponse(string path, FilterWorkerRequest request)
    {
        path = LocalSourcePathPolicy.Validate(path);
        if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device | FileAttributes.Offline)) != 0)
            throw new InvalidDataException("IFilter结果不是普通本机文件。");
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (input.Length is < 2 or > FilterWorkerContract.MaximumOutputBytes) throw new InvalidDataException("IFilter结果大小无效。");
        var bytes = new byte[(int)input.Length]; input.ReadExactly(bytes);
        if (input.ReadByte() != -1) throw new InvalidDataException("IFilter结果读取期间变化。");
        using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 5 });
        RejectInvalidShape(document.RootElement);
        var response = document.RootElement.Deserialize<FilterWorkerResponse>(new JsonSerializerOptions(Protocol.Json)
        { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, PropertyNameCaseInsensitive = false })
            ?? throw new InvalidDataException("IFilter回执缺失。");
        FilterWorkerContract.ValidateResponse(request, response);
        return response;
    }

    private static void RejectInvalidShape(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in value.EnumerateObject())
            {
                if (property.Name.Length > 32 || !names.Add(property.Name) || names.Count > 16)
                    throw new InvalidDataException("IFilter结果字段重复或过多。");
                RejectInvalidShape(property.Value);
            }
        }
        else if (value.ValueKind == JsonValueKind.Array)
        {
            if (value.GetArrayLength() > 4096) throw new InvalidDataException("IFilter结果数组超过预算。");
            foreach (var child in value.EnumerateArray()) RejectInvalidShape(child);
        }
        else if (value.ValueKind == JsonValueKind.String && value.GetString()!.Length > 1024 * 1024)
            throw new InvalidDataException("IFilter单个文字值超过预算。");
    }
}
