using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Search.Contracts;
using Search.Infrastructure.Files;
using Search.Infrastructure.WindowsSandbox;
using static Search.Infrastructure.Runtime.ReaderFaultPolicy;

namespace Search.Infrastructure.Reading;

public sealed partial class LocalContentReader
{
    private static readonly SemaphoreSlim VisualGate = new(1);
    private const int VisualPngLimit = 512 * 1024;
    private const long VisualSourceLimit = 128L * 1024 * 1024;

    public async Task<VisualPreviewResponse> VisualPreviewAsync(ResultItem item, VisualPreviewRequest request, CancellationToken cancellationToken)
    {
        ArchiveMemberContract.RequireOrdinaryResult(item);
        try { return await VisualPreviewCoreAsync(item, request, cancellationToken).ConfigureAwait(false); }
        catch (ReaderUnavailableException error)
        {
            CheckReadFailure(error);
            cancellationToken.ThrowIfCancellationRequested();
            return VisualUnavailable(request.Page, error.Message);
        }
    }

    private async Task<VisualPreviewResponse> VisualPreviewCoreAsync(ResultItem item, VisualPreviewRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(request);
        if (request.Sequence <= 0 || request.Page is < 1 or > 1_000_000 || item.JobId != request.JobId ||
            item.Id != request.ItemId || item.Sequence != request.Sequence) throw new ArgumentException("预览请求与所选结果不一致。", nameof(request));
        if ((request.ExpectedSourceHash is null) != (request.ExpectedProvider is null) ||
            request.ExpectedSourceHash is { } expected && (expected.Length != 64 || !expected.All(Uri.IsHexDigit)) ||
            request.ExpectedProvider is { } expectedProvider && (string.IsNullOrWhiteSpace(expectedProvider) || expectedProvider.Length > 128))
            throw new ArgumentException("预览来源标识无效，请重新选择文件。", nameof(request));
        cancellationToken.ThrowIfCancellationRequested();
        if (item.Coverage == ReadCoverage.Excluded) return VisualUnavailable(request.Page, "此文件已排除，本次未读取。");
        string path;
        try { path = LocalSourcePathPolicy.ValidateEnumerated(item.Path); }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        { return VisualChanged(request.Page, "文件已不存在，原预览已失效。", null, null); }
        catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException)
        { return VisualUnavailable(request.Page, "无法读取这个位置，请重新选择文件或文件夹。"); }
        var extension = Path.GetExtension(path).ToLowerInvariant();
        var provider = extension switch
        {
            ".pdf" => "visual:pdfbox-3.0.8-v1",
            ".png" or ".jpg" or ".jpeg" or ".bmp" or ".gif" => "visual:imageio-v1",
            ".tif" or ".tiff" => "visual:tiff-imageio-v1",
            _ => null
        };
        if (provider is null) return VisualUnavailable(request.Page, "这种文件暂不能显示图片或页面。");
        if (request.ExpectedProvider is { } previousProvider && previousProvider != provider)
            return VisualChanged(request.Page, "预览方式已调整，请重新选择文件。", null, provider);
        await VisualGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        string? hash = null;
        OwnedStaging? staging = null;
        WorkerReservation? workerReservation = null;
        var stagingAttempted = false;
        SourceStamp? before = null;
        VisualPreviewResponse? observedChange = null;
        VisualPreviewResponse Changed(string reason, string? sourceHash) =>
            observedChange = VisualChanged(request.Page, reason, sourceHash, provider);
        Exception? operationFailure = null;
        try
        {
            try
            {
                LocalSourcePathPolicy.Validate(assets);
                // The preview worker communicates through its result file, not a console.
                // Use the windowless launcher even for standalone readers so Windows does not
                // add a console host to the restricted job and prevent confirmed cleanup.
                const string launcher = "javaw.exe";
                if (!File.Exists(Path.Combine(assets, "jre", "bin", launcher)) ||
                    !File.Exists(Path.Combine(assets, "classes", "VisualPreviewWorker.class")))
                    return VisualUnavailable(request.Page, "页面预览组件缺失。", provider: provider);
                before = SourceStamp.Read(path);
                if (!request.CurrentSource && (before.Length != item.Size || before.Modified != item.Modified.UtcDateTime))
                    return Changed("文件已变化，请重新检查后预览。", null);
                if (before.Length > VisualSourceLimit) return VisualUnavailable(request.Page, "文件过大，本次未生成预览。", provider: provider);
                workerReservation = WorkerReservation.Acquire(needsStaging: true, readerOwner: this);
                var newStaging = Path.Combine(scratchRoot, Guid.NewGuid().ToString("N"));
                if (!TryPrepareScratch(scratchRoot, cancellationToken))
                {
                    var state = ObserveScratchSource(item, cancellationToken, before);
                    if (state == ScratchSourceState.Missing)
                        return Changed("文件已不存在，原预览已失效。", null);
                    if (state == ScratchSourceState.ChangedDuring || !request.CurrentSource && state == ScratchSourceState.Changed)
                        return Changed("文件已变化，请重新检查后预览。", null);
                    return VisualUnavailable(request.Page, state == ScratchSourceState.Unavailable
                        ? "无法确认文件状态，页面预览组件暂不可用。" : "页面预览组件暂不可用，文件内容无法确认。", provider: provider);
                }
                workerReservation.TrackStaging(newStaging);
                stagingAttempted = true;
                var inputName = "input" + extension;
                staging = OwnedStaging.Create(newStaging, Path.Combine(newStaging, inputName));
                var input = Path.Combine(staging.SessionDirectory, inputName);
                var trackedSource = RegisterTrackedSource();
                return await WithAsyncDisposableAsync(trackedSource, cancellationToken, async () =>
                {
                    var source = trackedSource.OpenRead(path);
                    if (source.Length > VisualSourceLimit) return VisualUnavailable(request.Page, "文件过大，本次未生成预览。", provider: provider);
                    var destination = staging.CreateInput();
                    var copiedCompletely = await WithAsyncDisposableAsync(destination, cancellationToken, async () =>
                    {
                        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                        var buffer = new byte[65536]; int read; long copied = 0;
                        while ((read = await sourceReads.ReadAsync(source, buffer, cancellationToken).ConfigureAwait(false)) != 0)
                        {
                            copied += read;
                            if (copied > VisualSourceLimit) return false;
                            digest.AppendData(buffer, 0, read);
                            await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                            SourceReadWaitContext.ReportProgress();
                        }
                        hash = Convert.ToHexString(digest.GetHashAndReset());
                        return true;
                    }).ConfigureAwait(false);
                    if (!copiedCompletely) return VisualUnavailable(request.Page, "文件过大，本次未生成预览。", provider: provider);
                    if (before != SourceStamp.Read(path) || !request.CurrentSource && item.SourceHash is { } recorded && !StringComparer.OrdinalIgnoreCase.Equals(recorded, hash) ||
                        request.ExpectedSourceHash is { } expectedHash && !StringComparer.OrdinalIgnoreCase.Equals(expectedHash, hash))
                        return Changed("文件已变化，请重新检查后预览。", hash);
                    var assetSession = GetConfiguredReaderSession(cancellationToken);
                    var workerAssets = assetSession is null ? assets : await BorrowReaderAssetsAsync(assetSession,
                        workerReservation, ReaderAssetPurpose.Java, cancellationToken).ConfigureAwait(false);
                    cancellationToken.ThrowIfCancellationRequested();
                    var sandbox = new SandboxProcess(JavaRuntimePath.ScratchRoot(scratchRoot, workerAssets), workerReservation, restrictChildProcesses: assetSession is not null);
                    return await WithDisposableAsync(sandbox, cancellationToken, async () =>
                    {
                        if (assetSession is null) sandbox.Grant(workerAssets, System.Security.AccessControl.FileSystemRights.ReadAndExecute, directory: true);
                        sandbox.Grant(input, System.Security.AccessControl.FileSystemRights.Read, directory: false);
                        var output = Path.Combine(sandbox.ScratchDirectory, "visual.json");
                        var requestId = Guid.NewGuid().ToString("N");
                        string[] arguments = ["-Xmx192m", "-XX:MaxMetaspaceSize=96m", "-XX:ReservedCodeCacheSize=32m", "-XX:+UseSerialGC",
                            "-Djava.awt.headless=true", "-Djava.security.manager=OfflineNetworkGuard", "-Dfilesearch.local.drives=" + OfflineReaderDrives.For(workerAssets, sandbox.ScratchDirectory, input), "-Djava.io.tmpdir=" + sandbox.ScratchDirectory, "-Duser.home=" + sandbox.ScratchDirectory,
                            "-Djavax.xml.accessExternalDTD=", "-Djavax.xml.accessExternalSchema=", "-Djavax.xml.accessExternalStylesheet=",
                            .. JavaRuntimePath.WorkerArguments(sandbox, workerAssets, "VisualPreviewWorker", input, output, requestId,
                                request.Page.ToString(System.Globalization.CultureInfo.InvariantCulture))];
                        var outcome = await sandbox.RunAsync(Path.Combine(workerAssets, "jre", "bin", launcher), arguments,
                            output, TimeSpan.FromSeconds(20), cancellationToken, ProcessPriorityClass.Normal).ConfigureAwait(false);
                        if (outcome.Failure is not null || outcome.ExitCode != 0 || !File.Exists(output))
                            return VisualUnavailable(request.Page, outcome.Failure switch
                            {
                                "ParserTimeout" => "页面预览超时，可稍后重试。",
                                JavaRuntimePath.Unsupported => JavaRuntimePath.UnsupportedReason,
                                _ => "页面未能生成，请稍后重试。"
                            }, hash, provider);
                        if (new FileInfo(output).Length > 768 * 1024) return VisualUnavailable(request.Page, "预览内容超过限额。", hash, provider);
                        var stream = File.OpenRead(output);
                        return await WithAsyncDisposableAsync(stream, cancellationToken, async () =>
                        {
                            using var json = await JsonDocument.ParseAsync(stream, new JsonDocumentOptions { MaxDepth = 8 }, cancellationToken).ConfigureAwait(false);
                            var root = json.RootElement;
                            if (root.GetProperty("protocol").GetInt32() != 1 || root.GetProperty("requestId").GetString() != requestId ||
                                !root.GetProperty("terminal").GetBoolean() || root.GetProperty("page").GetInt32() != request.Page)
                                return VisualUnavailable(request.Page, "页面预览结果不完整。", hash, provider);
                            if (root.GetProperty("status").GetString() == "failed")
                            {
                                var reason = root.GetProperty("reason").GetString() switch
                                {
                                    "ProtectedSource" => "文件受保护，本次未生成页面预览。",
                                    "PageOutOfRange" => "这一页不存在，请选择其他页。",
                                    "ImageTooLarge" or "ImageBudgetExceeded" => "图片过大，本次未生成预览。",
                                    "UnsupportedFormat" => "这种文件暂不能显示图片或页面。",
                                    _ => "文件损坏或暂时无法生成页面预览。"
                                };
                                return VisualUnavailable(request.Page, reason, hash, provider);
                            }
                            if (root.GetProperty("status").GetString() != "complete" || root.GetProperty("protectedSource").GetBoolean() ||
                                root.GetProperty("provider").GetString() != provider) return VisualUnavailable(request.Page, "页面预览结果不完整。", hash, provider);
                            var encoded = root.GetProperty("png").GetString();
                            if (encoded is null || encoded.Length > 4 * ((VisualPngLimit + 2) / 3)) return VisualUnavailable(request.Page, "预览内容超过限额。", hash, provider);
                            var png = Convert.FromBase64String(encoded);
                            var width = root.GetProperty("width").GetInt32(); var height = root.GetProperty("height").GetInt32();
                            var pages = root.GetProperty("pageCount").GetInt32();
                            if (png.Length is < 33 or > VisualPngLimit || !png.AsSpan(0, 8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }) ||
                                !png.AsSpan(12, 4).SequenceEqual("IHDR"u8) || BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16, 4)) != width ||
                                BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20, 4)) != height || width is < 1 or > 1200 || height is < 1 or > 1200 ||
                                (long)width * height > 1_000_000 || pages < request.Page || pages > 1_000_000 ||
                                extension is not (".pdf" or ".tif" or ".tiff") && pages != 1)
                                return VisualUnavailable(request.Page, "页面预览结果不完整。", hash, provider);
                            cancellationToken.ThrowIfCancellationRequested();
                            if (before != SourceStamp.Read(path)) return Changed("文件已变化，请重新检查后预览。", hash);
                            var result = new VisualPreviewResponse(png, request.Page, pages, width, height, false, null, hash, provider);
                            // Keep room for the existing RpcResponse envelope and its bounded request ID.
                            return JsonSerializer.SerializeToUtf8Bytes(result, Protocol.Json).Length <= Protocol.MaxFrameBytes - 4096
                                ? result : VisualUnavailable(request.Page, "预览内容超过限额。", hash, provider);
                        }).ConfigureAwait(false);
                    }).ConfigureAwait(false);
                }).ConfigureAwait(false);
            }
            catch (OperationCanceledException error) { CheckReadFailure(error); throw; }
            catch (ReaderUnavailableException) { throw; }
            catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
            {
                operationFailure = error;
                CheckVisualFailure(error);
                cancellationToken.ThrowIfCancellationRequested();
                return observedChange ?? VisualSourceAfterFailure(item, request, before, hash, provider, cancellationToken);
            }
            catch (Exception error) when (error is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
            { operationFailure = error; CheckReadFailure(error); cancellationToken.ThrowIfCancellationRequested(); return observedChange ?? VisualUnavailable(request.Page, "页面预览结果不完整。", hash, provider); }
            catch (OwnedStaging.ReaderWorkspace.ReaderSessionCapacityException error)
            { operationFailure = error; CheckReadFailure(error); cancellationToken.ThrowIfCancellationRequested(); return observedChange ?? VisualUnavailable(request.Page, "文档读取暂时不可用，无法显示预览。", hash, provider); }
            catch (OwnedStaging.ReaderWorkspace.ReaderWorkspaceUnavailableException error)
            { operationFailure = error; CheckReadFailure(error); cancellationToken.ThrowIfCancellationRequested(); return observedChange ?? VisualUnavailable(request.Page, "文档读取环境暂不可用，无法显示预览。", hash, provider); }
            catch (ReaderCapacityException error)
            { operationFailure = error; CheckReadFailure(error); cancellationToken.ThrowIfCancellationRequested(); return observedChange ?? VisualUnavailable(request.Page, error.Message, hash, provider); }
            catch (ReaderAssetInvalidException error)
            { operationFailure = error; CheckReadFailure(error); cancellationToken.ThrowIfCancellationRequested(); return observedChange ?? VisualUnavailable(request.Page, error.Message, hash, provider); }
            catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException or
                System.ComponentModel.Win32Exception or System.Runtime.InteropServices.COMException or System.Security.SecurityException)
            { operationFailure = error; CheckReadFailure(error); cancellationToken.ThrowIfCancellationRequested(); return observedChange ?? VisualUnavailable(request.Page, "无法读取或生成页面预览。", hash, provider); }
        }
        catch (Exception error) { operationFailure = error; throw; }
        finally
        {
            var stagingComplete = !stagingAttempted;
            Exception? cleanupFailure = null;
            try
            {
                if (staging is not null && workerReservation?.StagingCleanupAllowed == true)
                {
                    stagingComplete = staging.TryDeleteAfterWorker();
                    if (stagingComplete) staging.Dispose();
                    else workerReservation.DeferStaging(staging);
                }
            }
            catch (Exception error) { cleanupFailure = error; }
            try { if (workerReservation is not null) { workerReservation.CompleteStaging(stagingComplete); workerReservation.Dispose(); } }
            catch (Exception error) { cleanupFailure = cleanupFailure is null ? error : new AggregateException(cleanupFailure, error); }
            finally { VisualGate.Release(); }
            if (!stagingComplete && cleanupFailure is null) cleanupFailure = new IOException("读取组件资源尚未安全释放。");
            if (cleanupFailure is not null)
            {
                ThrowReadCleanupFailure(operationFailure, cleanupFailure, cancellationToken);
                // A successful render can still leave its staging resources unconfirmed.
                cleanupFailure.Data["ReadCleanupFailure"] = true;
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(cleanupFailure).Throw();
            }
        }
    }

    private static VisualPreviewResponse VisualUnavailable(int page, string reason, string? hash = null, string? provider = null) =>
        new([], page, 0, 0, 0, false, reason, hash, provider);
    private static VisualPreviewResponse VisualChanged(int page, string reason, string? hash, string? provider) =>
        new([], page, 0, 0, 0, true, reason, hash, provider);

    private static VisualPreviewResponse VisualSourceAfterFailure(ResultItem item, VisualPreviewRequest request,
        SourceStamp? before, string? hash, string? provider, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            var path = LocalSourcePathPolicy.ValidateEnumerated(item.Path);
            var attributes = File.GetAttributes(path);
            token.ThrowIfCancellationRequested();
            if ((attributes & FileAttributes.Directory) != 0)
                return VisualChanged(request.Page, "文件已变化，请重新检查后预览。", hash, provider);
            var current = SourceStamp.Read(path);
            token.ThrowIfCancellationRequested();
            if (before is not null && before != current ||
                !request.CurrentSource && (current.Length != item.Size || current.Modified != item.Modified.UtcDateTime))
                return VisualChanged(request.Page, "文件已变化，请重新检查后预览。", hash, provider);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            CheckVisualFailure(error);
            token.ThrowIfCancellationRequested();
            return VisualChanged(request.Page, "文件已变化或不存在，原预览已失效。", hash, provider);
        }
        catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            CheckVisualFailure(error);
            token.ThrowIfCancellationRequested();
            return VisualUnavailable(request.Page, "无法确认文件状态，页面预览组件暂不可用。", hash, provider);
        }
        return VisualUnavailable(request.Page, "页面预览组件暂不可用，文件内容无法确认。", hash, provider);
    }

    private static void CheckVisualFailure(Exception error)
    {
        var inspected = ScanSessionFault(error);
        if (inspected.Fatal is { } fatal)
        {
            if (!ReferenceEquals(fatal, error)) NoteSessionFault(fatal, "VisualPreviewFailure", error);
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(fatal).Throw();
        }
        if (inspected.Incomplete) throw new IOException("页面预览故障无法确认。", error);
    }
}
