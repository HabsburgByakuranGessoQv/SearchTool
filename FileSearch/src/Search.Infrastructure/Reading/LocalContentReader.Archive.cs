using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Text.Json;
using Search.Contracts;
using Search.Infrastructure.Files;
using Search.Infrastructure.Archives;
using Search.Infrastructure.Runtime;
using Search.Infrastructure.WindowsSandbox;
using static Search.Infrastructure.Runtime.ReaderFaultPolicy;

namespace Search.Infrastructure.Reading;

internal sealed record ArchiveInventory(string ContainerPath, string SourceHash, ArchiveListing Listing)
{
    internal ArchiveMemberRoute? Route { get; init; }
}
internal sealed record ArchiveMemberRead<T>(ArchiveMemberReference Member, T? Value, string? Failure);

public sealed partial class LocalContentReader
{
    internal Action<string>? ArchiveStagedForChecks { get; set; }
    // Archive scan and preview callers supply explicit resource budgets.
    internal Task<ArchiveInventory> ListArchiveAsync(string sourcePath, int maximumEntries, long maximumArchiveBytes,
        CancellationToken cancellationToken, ArchiveMemberRoute? route = null)
    {
        if (maximumEntries is < 1 or > 100000) throw new ArgumentOutOfRangeException(nameof(maximumEntries));
        return RunArchiveAsync(sourcePath, maximumArchiveBytes, null, "list", maximumEntries.ToString(System.Globalization.CultureInfo.InvariantCulture), 0, null,
            (root, requestId, hash, path, _) => Task.FromResult(new ArchiveInventory(path, hash,
                ArchiveWorkerProtocol.ReadListing(root, requestId, hash, maximumEntries)) { Route = route }), cancellationToken, memberRoute: route);
    }

    // The consumer returns staged facts; callers publish them only after this method confirms the source is unchanged.
    internal Task<T> WithArchiveMemberAsync<T>(ArchiveMemberReference reference, long maximumArchiveBytes, long maximumMemberBytes,
        Func<Stream, CancellationToken, Task<T>> consume, CancellationToken cancellationToken)
    {
        var member = ArchiveMemberContract.Copy(reference);
        ArgumentNullException.ThrowIfNull(consume);
        if (member.EntryIndex >= 100000 || maximumMemberBytes is < 1 or > 1073741824 || member.UncompressedSize > maximumMemberBytes)
            throw new ArgumentOutOfRangeException(nameof(maximumMemberBytes));
        return RunArchiveAsync(member.ContainerPath, maximumArchiveBytes, member.ContainerSha256, "extract", member.EntryIndex.ToString(System.Globalization.CultureInfo.InvariantCulture), maximumMemberBytes, null,
            async (root, requestId, _, _, scratch) =>
            {
                var name = ArchiveWorkerProtocol.ReadExtractedFile(root, requestId, member);
                var path = Path.Combine(scratch, name);
                var attributes = File.GetAttributes(path);
                if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0) throw new InvalidDataException("压缩包成员读取结果无效。");
                var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
                return await WithAsyncDisposableAsync(stream, cancellationToken, async () =>
                {
                    if (stream.Length != member.UncompressedSize) throw new InvalidDataException("压缩包成员读取结果不完整。");
                    return await consume(stream, cancellationToken).ConfigureAwait(false);
                }).ConfigureAwait(false);
            }, cancellationToken, memberRoute: member.Route);
    }

    // Values remain private to this operation until the source and resource cleanup are confirmed.
    internal Task<ArchiveMemberRead<T>[]> WithArchiveMembersAsync<T>(IReadOnlyList<ArchiveMemberReference> references,
        long maximumArchiveBytes, long maximumMemberBytes, long maximumTotalBytes,
        Func<ArchiveMemberReference, Stream, CancellationToken, Task<T>> consume, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(references);
        ArgumentNullException.ThrowIfNull(consume);
        if (references.Count is < 1 or > 256 || maximumMemberBytes is < 1 or > 1073741824 || maximumTotalBytes is < 1 or > 1073741824)
            throw new ArgumentOutOfRangeException(nameof(references));
        var members = references.Select(ArchiveMemberContract.Copy).OrderBy(member => member.EntryIndex).ToArray();
        var first = members[0];
        if (members.Any(member => member.EntryIndex >= 100000 ||
                !string.Equals(member.ContainerPath, first.ContainerPath, StringComparison.Ordinal) ||
                !string.Equals(member.ContainerSha256, first.ContainerSha256, StringComparison.OrdinalIgnoreCase) ||
                member.Route != first.Route) ||
            members.Select(member => member.EntryIndex).Distinct().Count() != members.Length)
            throw new ArgumentException("压缩包成员必须属于同一个文件且不能重复。", nameof(references));
        var indices = string.Join(",", members.Select(member => member.EntryIndex.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        return RunArchiveAsync(first.ContainerPath, maximumArchiveBytes, first.ContainerSha256, "batch", indices, maximumMemberBytes, maximumTotalBytes,
            async (root, requestId, _, _, scratch) =>
            {
                var entries = ArchiveWorkerProtocol.ReadBatch(root, requestId, members, maximumMemberBytes, maximumTotalBytes);
                var results = new List<ArchiveMemberRead<T>>(entries.Length);
                foreach (var entry in entries)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (entry.Failure is not null) { results.Add(new(entry.Member, default, entry.Failure)); continue; }
                    var path = Path.Combine(scratch, entry.File!);
                    var attributes = File.GetAttributes(path);
                    if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0) throw new InvalidDataException("压缩包成员读取结果无效。");
                    var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
                    var value = await WithAsyncDisposableAsync(stream, cancellationToken, async () =>
                    {
                        if (stream.Length != entry.Member.UncompressedSize) throw new InvalidDataException("压缩包成员读取结果不完整。");
                        return await consume(entry.Member, stream, cancellationToken).ConfigureAwait(false);
                    }).ConfigureAwait(false);
                    results.Add(new(entry.Member, value, null));
                }
                return results.ToArray();
            }, cancellationToken, memberRoute: first.Route);
    }

    private async Task<T> RunArchiveAsync<T>(string sourcePath, long maximumArchiveBytes, string? expectedHash, string action,
        string number, long memberLimit, long? totalLimit, Func<JsonElement, string, string, string, string, Task<T>> readResult, CancellationToken cancellationToken,
        bool mail = false, ArchiveMemberRoute? memberRoute = null)
    {
        using var publications = BeginParseCachePublication();
        var result = await RunArchiveCoreAsync(sourcePath, maximumArchiveBytes, expectedHash, action, number, memberLimit,
            totalLimit, readResult, cancellationToken, mail, memberRoute).ConfigureAwait(false);
        // RunArchiveCoreAsync has now completed its finally block, including all
        // source leases, worker and staging cleanup. Failed operations never commit.
        cancellationToken.ThrowIfCancellationRequested();
        await publications.CommitAsync(cancellationToken).ConfigureAwait(false);
        return result;
    }

    private async Task<T> RunArchiveCoreAsync<T>(string sourcePath, long maximumArchiveBytes, string? expectedHash, string action,
        string number, long memberLimit, long? totalLimit, Func<JsonElement, string, string, string, string, Task<T>> readResult, CancellationToken cancellationToken,
        bool mail, ArchiveMemberRoute? memberRoute)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (maximumArchiveBytes < 1) throw new ArgumentOutOfRangeException(nameof(maximumArchiveBytes));
        var path = LocalSourcePathPolicy.ValidateEnumerated(sourcePath);
        LocalSourcePathPolicy.Validate(assets);
        var launcher = Path.Combine(assets, "jre", "bin", "javaw.exe");
        if (mail && memberRoute is not null) throw new ArgumentException("邮件不能使用压缩包成员路线。", nameof(memberRoute));
        var archiveRoute = mail ? default : ArchiveFormatRoute.ForMember(path, memberRoute);
        var worker = mail ? MailAttachmentContract.IsPstPath(path) ? "PstAttachmentWorker" :
            MailAttachmentContract.IsMailboxPath(path) ? "MboxAttachmentWorker" : "MailAttachmentWorker" : archiveRoute.Worker;
        var sourceKind = mail ? "邮件" : "压缩包";
        var mailExtension = mail ? Path.GetExtension(path).ToLowerInvariant() : null;
        if (mail && mailExtension is not (".eml" or ".msg" or ".mbox" or ".pst")) throw new ArgumentException("暂不支持此邮件格式。", nameof(sourcePath));
        if (!File.Exists(launcher) || !File.Exists(Path.Combine(assets, "classes", worker + ".class")))
            throw new IOException(sourceKind + "读取组件缺失，请重新打开软件。");
        await DocumentGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        var documentGateHeld = true;
        WorkerReservation? reservation = null;
        string? staging = null;
        var stagingAttempted = false;
        Exception? operationFailure = null;
        try
        {
            reservation = WorkerReservation.Acquire(needsStaging: true, readerOwner: this);
            var newStaging = Path.Combine(scratchRoot, Guid.NewGuid().ToString("N"));
            if (!TryPrepareScratch(scratchRoot, cancellationToken)) throw new IOException(sourceKind + "读取空间暂不可用。");
            reservation.TrackStaging(newStaging);
            stagingAttempted = true;
            if (!TryPrepareScratch(newStaging, cancellationToken, requireNew: true)) throw new IOException(sourceKind + "读取空间暂不可用。");
            staging = newStaging;
            var input = Path.Combine(staging, "input" + (mail ? mailExtension : archiveRoute.StagedExtension));
            var before = SourceStamp.Read(path);
            if (before.Length > maximumArchiveBytes) throw new IOException(sourceKind + "超过本次读取限额。");
            var tracked = RegisterTrackedSource();
            return await WithAsyncDisposableAsync(tracked, cancellationToken, async () =>
            {
                var source = tracked.OpenRead(path);
                if (source.Length > maximumArchiveBytes) throw new IOException(sourceKind + "超过本次读取限额。");
                var destination = new FileStream(input, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, FileOptions.Asynchronous);
                var hash = await WithAsyncDisposableAsync(destination, cancellationToken, async () =>
                {
                    using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                    var buffer = new byte[65536]; long copied = 0; int read;
                    while ((read = await sourceReads.ReadAsync(source, buffer, cancellationToken).ConfigureAwait(false)) != 0)
                    {
                        if (read > maximumArchiveBytes - copied) throw new IOException(sourceKind + "超过本次读取限额。");
                        copied += read; digest.AppendData(buffer, 0, read);
                        await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                        SourceReadWaitContext.ReportProgress();
                    }
                    return Convert.ToHexString(digest.GetHashAndReset());
                }).ConfigureAwait(false);
                if (before != SourceStamp.Read(path)) throw new IOException(sourceKind + "读取时发生变化，请重新扫描。");
                if (expectedHash is not null && !string.Equals(expectedHash, hash, StringComparison.OrdinalIgnoreCase))
                    throw new IOException(sourceKind + "已变化，请重新扫描。");
                var stagedPin = new FileStream(input, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
                return await WithAsyncDisposableAsync(stagedPin, cancellationToken, async () =>
                {
                    if (mail) MailAttachmentStagedForChecks?.Invoke(input);
                    else ArchiveStagedForChecks?.Invoke(input);
                    var assetSession = GetConfiguredReaderSession(cancellationToken);
                    var workerAssets = assetSession is null ? assets : await BorrowReaderAssetsAsync(assetSession,
                        reservation, ReaderAssetPurpose.Java, cancellationToken).ConfigureAwait(false);
                    var sandbox = new SandboxProcess(JavaRuntimePath.ScratchRoot(scratchRoot, workerAssets), reservation, restrictChildProcesses: assetSession is not null);
                    return await WithDisposableAsync(sandbox, cancellationToken, async () =>
                    {
                        if (assetSession is null) sandbox.Grant(workerAssets, FileSystemRights.ReadAndExecute, directory: true);
                        sandbox.Grant(input, FileSystemRights.Read, directory: false);
                        var requestId = Guid.NewGuid().ToString("N");
                        var output = Path.Combine(sandbox.ScratchDirectory, "result-" + requestId + ".json");
                        List<string> arguments = ["-Xmx192m", "-XX:MaxMetaspaceSize=96m", "-XX:ReservedCodeCacheSize=32m", "-XX:+UseSerialGC",
                            "-Djava.awt.headless=true", "-Djava.security.manager=OfflineNetworkGuard", "-Dfilesearch.local.drives=" + OfflineReaderDrives.For(workerAssets, sandbox.ScratchDirectory, input),
                            "-Djava.io.tmpdir=" + sandbox.ScratchDirectory, "-Duser.home=" + sandbox.ScratchDirectory,
                            .. JavaRuntimePath.WorkerArguments(sandbox, workerAssets, worker, input, output, requestId, action, hash, number,
                                memberLimit.ToString(System.Globalization.CultureInfo.InvariantCulture))];
                        if (!mail && archiveRoute.SingleMember) arguments.Add(ArchiveFormatRoute.SingleMemberName(path));
                        if (totalLimit is { } limit) arguments.Add(limit.ToString(System.Globalization.CultureInfo.InvariantCulture));
                        var outcome = await sandbox.RunAsync(Path.Combine(workerAssets, "jre", "bin", "javaw.exe"), arguments,
                            output, TimeSpan.FromSeconds(60), cancellationToken, ProcessPriorityClass.Normal).ConfigureAwait(false);
                        if (outcome.Failure is not null || outcome.ExitCode != 0 || !File.Exists(output))
                            throw new IOException(outcome.Failure switch
                            {
                                "ParserTimeout" => sourceKind + "读取超时，请稍后重试。",
                                JavaRuntimePath.Unsupported => JavaRuntimePath.UnsupportedReason,
                                _ => sourceKind + "读取中断，请稍后重试。"
                            });
                        if (new FileInfo(output).Length > 32L * 1024 * 1024) throw new IOException(sourceKind + "成员列表超过本次读取限额。");
                        var response = File.OpenRead(output);
                        return await WithAsyncDisposableAsync(response, cancellationToken, async () =>
                        {
                            using var json = await JsonDocument.ParseAsync(response, new JsonDocumentOptions { MaxDepth = 8 }, cancellationToken).ConfigureAwait(false);
                            // The worker has exited; consumers may need the document reader, which uses the same gate.
                            DocumentGate.Release();
                            documentGateHeld = false;
                            var result = await readResult(json.RootElement, requestId, hash, path, sandbox.ScratchDirectory).ConfigureAwait(false);
                            cancellationToken.ThrowIfCancellationRequested();
                            if (before != SourceStamp.Read(path)) throw new IOException(sourceKind + "读取时发生变化，请重新扫描。");
                            return result;
                        }).ConfigureAwait(false);
                    }).ConfigureAwait(false);
                }).ConfigureAwait(false);
            }).ConfigureAwait(false);
        }
        catch (Exception error) { operationFailure = error; CheckReadFailure(error); throw; }
        finally
        {
            var stagingComplete = !stagingAttempted;
            Exception? cleanupFailure = null;
            try
            {
                if (staging is not null && reservation?.StagingCleanupAllowed == true &&
                    StringComparer.OrdinalIgnoreCase.Equals(Path.GetDirectoryName(staging), Path.TrimEndingDirectorySeparator(scratchRoot)))
                {
                    try { Directory.Delete(staging, recursive: true); stagingComplete = true; }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException) { cleanupFailure = error; }
                }
            }
            catch (Exception error) { cleanupFailure = error; }
            try { if (reservation is not null) { reservation.CompleteStaging(stagingComplete); reservation.Dispose(); } }
            catch (Exception error) { cleanupFailure = cleanupFailure is null ? error : new AggregateException(cleanupFailure, error); }
            finally { if (documentGateHeld) DocumentGate.Release(); }
            if (!stagingComplete && cleanupFailure is null) cleanupFailure = new IOException(sourceKind + "读取资源尚未安全释放。");
            if (cleanupFailure is not null)
            {
                ThrowReadCleanupFailure(operationFailure, cleanupFailure, cancellationToken);
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(cleanupFailure).Throw();
            }
        }
    }
}
