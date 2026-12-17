using System.Text.Json;
using Search.Contracts;
using Search.Infrastructure.Reading;
using Search.Infrastructure.Runtime;

namespace Search.CoreHost;

/// <summary>Bounded source requests, independently reachable controls and quota-aware work deadlines.</summary>
internal static class ReadAwareRpcSession
{
    internal sealed record Timing(TimeSpan Header, TimeSpan Work, TimeSpan Progress)
    {
        internal static readonly Timing Default = new(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(10));
    }

    internal static bool ReadsSource(string command) => command is "fileListPrepare" or "filterConfigurationObserve" or "scanComparison" or "bodyIndexSnapshotCopy" or "bodyIndexSnapshotInspect" or "bodyIndexSnapshotImport" or "bodyIndexQuery" or "bodyIndexRenewalReceipt" or "bodyIndexSnapshotImportReceipt" or "bodyIndexBuildReceipt" or "bodyIndexDefinition" or
        "start" or "resolveDesktopConditionLocations" or "previewDesktopLocationExpression" or "readDesktopConditionSources" or "readDesktopLocationList" or "readRuleTextExamplePair" or "wordListExamples" or "preparePublicLocationFilters" or "beginResultScope" or "appendResultScope" or "sealResultScope" or "mcpResults" or "mcpDetails" or
        "wordList" or "referenceWords" or "referenceNameWords" or "referenceWordsSmartQuotes" or "referenceNameSmartQuotes" or "readLegacyWordListSettings" or "previewRuleTextImport" or "fileHash" or "preview" or "findInFile" or "navigateHits" or "visualPreview" or "explain" or "complete-result" or "archiveTransfer" or "reportEvidence" or "reportTermEvidence" or "portableImport" or "portableImportReceipt" or "portableList" or "portableCopy" or "portableCreate" or "portableCreateAll" or "portableViewOpen" or "portableViewSession" or "portableViewPage" or "portableViewRows" or "portableViewSelection" or "portableViewOrderedPage" or "portableViewOrderedRows";
    internal static bool ReportsReadingProgress(string command) => command is "fileListPrepare" or "scanComparison" or "bodyIndexSnapshotCopy" or "bodyIndexSnapshotInspect" or "bodyIndexSnapshotImport" or "bodyIndexQuery" or "bodyIndexRenewalReceipt" or "bodyIndexSnapshotImportReceipt" or "bodyIndexBuildReceipt" or "bodyIndexDefinition" or "start" or "preparePublicLocationFilters" or "wordList" or "referenceWords" or "referenceNameWords" or "referenceWordsSmartQuotes" or "referenceNameSmartQuotes" or "previewRuleTextImport" or "fileHash" or "visualPreview" or
        "complete-result" or "preview" or "findInFile" or "navigateHits" or "explain" or "archiveTransfer" or "reportEvidence" or "reportTermEvidence" or "portableImport" or "portableImportReceipt" or "portableList" or "portableCopy" or "portableCreate" or "portableCreateAll" or "portableViewOpen" or "portableViewSession" or "portableViewPage" or "portableViewRows" or "portableViewSelection" or "portableViewOrderedPage" or "portableViewOrderedRows";

    internal static async Task<bool> RunAsync(Stream pipe, SemaphoreSlim readSlots, CancellationToken hostStopping,
        Func<RpcRequest, CancellationToken, Task<object>> dispatch, Func<Exception, string> safeMessage, Timing? timing = null,
        CancellationToken headerStopping = default, Func<Stream, RpcRequest, CancellationToken, Task>? mcpLease = null,
        Func<Stream, RpcRequest, CancellationToken, Task<RpcRequest>>? authenticateMcp = null,
        Func<RpcRequest, CancellationToken, Task<object>>? dispatchMcp = null,
        Func<Stream, RpcRequest, CancellationToken, Task>? mcpSpecial = null,
        Func<RpcRequest, Stream, CancellationToken, Task<ArchiveTransferReceipt>>? archiveTransfer = null,
        Func<RpcRequest, Stream, CancellationToken, Task<ArchiveTransferReceipt>>? reportTransfer = null,
        Func<RpcRequest, Stream, Func<RpcResponse, CancellationToken, Task>, Action, CancellationToken, Task<object>>? portableTransfer = null,
        Func<RpcRequest, Stream, Func<RpcResponse, CancellationToken, Task>, Action, CancellationToken, Task<object>>? indexSnapshotTransfer = null,
        Func<RpcRequest, byte[], Stream, CancellationToken, Task<ArchiveTransferReceipt>>? examplesTransfer = null)
    {
        timing ??= Timing.Default;
        using var header = CancellationTokenSource.CreateLinkedTokenSource(hostStopping, headerStopping);
        header.CancelAfter(timing.Header);
        using var monitorStopping = new CancellationTokenSource();
        using var progressStopping = new CancellationTokenSource();
        using var writes = new SemaphoreSlim(1);
        RpcRequest? request = null;
        ReadWaitWorkBudget? work = null;
        Task? disconnected = null, progress = null;
        var admittedRead = false;
        var frameSafe = true;
        var authenticated = false;
        Search.Application.IMcpReadReply? mcpStatus = null;
        try
        {
            var rawRequest = await Frames.ReadAsync<JsonElement>(pipe, header.Token).ConfigureAwait(false);
            request = rawRequest.Deserialize<RpcRequest>(Protocol.Json) ?? throw new InvalidDataException("操作信息无效。");
            if (string.IsNullOrWhiteSpace(request.RequestId) || request.RequestId.Length > 128 ||
                string.IsNullOrWhiteSpace(request.Command) || request.Command.Length > 32)
            {
                request = null;
                throw new InvalidDataException("操作信息无效。");
            }
            if (request.ProtocolVersion != Protocol.Version) throw new InvalidDataException("软件组件版本不一致，请重新打开软件。");
            if (ExitProtocol.MentionsExit(rawRequest)) ExitProtocol.ValidateEnvelope(rawRequest);
            if (PortableWorkspaceProtocol.IsCommand(request.Command)) request = PortableWorkspaceProtocol.ReadRequest(rawRequest);
            if (BodyIndexProtocol.Mentions(rawRequest)) request = BodyIndexProtocol.ReadRequest(rawRequest);
            if (ResultAnnotationProtocol.Mentions(rawRequest)) request = ResultAnnotationProtocol.ReadRequest(rawRequest);
            if (ScanComparisonProtocol.Mentions(rawRequest)) request = ScanComparisonProtocol.ReadRequest(rawRequest);
            if (FilterConfigurationContract.Mentions(rawRequest)) request = FilterConfigurationContract.ReadRequest(rawRequest);
            if (ConverterConfigurationProtocol.Mentions(rawRequest)) request = ConverterConfigurationProtocol.ReadRequest(rawRequest);
            if (ReferenceFileListProtocol.Mentions(rawRequest)) request = ReferenceFileListProtocol.ReadRequest(rawRequest);
            if (mcpSpecial is not null && request.Command is ("mcpOpenSession" or "mcpDesktopPending" or "mcpDesktopConnections" or "mcpDesktopApprove" or "mcpDesktopRetire" or "mcpDesktopState" or "mcpDesktopSetEnabled"))
            {
                header.CancelAfter(Timeout.InfiniteTimeSpan);
                using var specialStopping = CancellationTokenSource.CreateLinkedTokenSource(hostStopping, headerStopping);
                await mcpSpecial(pipe, request, specialStopping.Token).ConfigureAwait(false);
                return false;
            }
            if (request.Command.StartsWith("mcpSecure", StringComparison.Ordinal) && authenticateMcp is not null && dispatchMcp is not null)
            {
                request = await authenticateMcp(pipe, request, header.Token).ConfigureAwait(false);
                authenticated = true;
            }
            if (request.Command == "mcpBeginDelivery" && mcpLease is not null && (authenticateMcp is null || authenticated))
            {
                // This connection carries a second frame, so the normal disconnect reader must not start.
                using var leaseStopping = CancellationTokenSource.CreateLinkedTokenSource(hostStopping, headerStopping);
                await mcpLease(pipe, request, leaseStopping.Token).ConfigureAwait(false);
                return false;
            }
            var source = ReadsSource(request.Command);
            if (source && !(admittedRead = readSlots.Wait(0))) throw new ReadRequestBusyException();
            var readingProgress = ReportsReadingProgress(request.Command);
            work = new ReadWaitWorkBudget(hostStopping, TimeProvider.System, timing.Work, idleTimeout: readingProgress);
            header.CancelAfter(Timeout.InfiniteTimeSpan);
            byte[]? exampleUpload = null;
            if (request.Command == "wordListExamples" && examplesTransfer is not null)
            {
                if (!request.Payload.TryGetProperty("sampleBytes", out var size) || !size.TryGetInt32(out var length) ||
                    length is < 0 or > 10 * 1024 * 1024) throw new ArgumentException("正反例集合数据过大或不完整。");
                exampleUpload = new byte[length];
                await pipe.ReadExactlyAsync(exampleUpload, work.Token).ConfigureAwait(false);
            }
            // Uploads own the incoming frames. A second reader would consume their data.
            if (request.Command != "portableImport" && !BodyIndexSnapshotProtocol.IsUpload(request.Command)) disconnected = MonitorDisconnectAsync(pipe, work, monitorStopping.Token);
            using var observation = source ? SourceReadWaitContext.Observe(work) : null;
            using var legacyProgress = readingProgress ? Search.Application.LegacyReplayProgress.Observe(work.ReportProgress, work.EnterWait) : null;
            if (source) progress = ReportReadWaitAsync(request.RequestId, work, WriteAsync, timing.Progress, progressStopping.Token, readingProgress);
            var transfer = request.Command switch { "archiveTransfer" => archiveTransfer, "reportEvidence" or "reportTermEvidence" => reportTransfer, _ => null };
            if (transfer is not null || exampleUpload is not null)
            {
                var maximum = request.Command switch
                {
                    "archiveTransfer" => ArchiveTransferContract.MaximumBytes,
                    "reportTermEvidence" => ReportTermEvidenceContract.MaximumBytes,
                    "wordListExamples" => Search.Client.RuleTextExampleFile.MaximumBytes,
                    _ => long.MaxValue
                };
                using var output = new ArchiveTransferStream(request.RequestId, async (frame, cancellation) =>
                {
                    await WriteAsync(frame, cancellation).ConfigureAwait(false);
                    work.ReportProgress();
                }, maximum);
                var receipt = exampleUpload is not null
                    ? await examplesTransfer!(request, exampleUpload, output, work.Token).ConfigureAwait(false)
                    : await transfer!(request, output, work.Token).ConfigureAwait(false);
                if (receipt.Length != output.Length || receipt.Length < 0 || receipt.Length > maximum ||
                    receipt.Sha256 is not { Length: 64 } || receipt.Sha256.Any(character => !Uri.IsHexDigit(character)))
                    throw new InvalidDataException("文件交接结果无法确认。");
                await StopProgressAsync().ConfigureAwait(false);
                var finalFrame = new ArchiveTransferFrame(output.Length, Receipt: receipt);
                await WriteAsync(new RpcResponse(request.RequestId, true, JsonSerializer.SerializeToElement(finalFrame, Protocol.Json)),
                    work.Token).ConfigureAwait(false);
                return false;
            }
            var response = BodyIndexSnapshotProtocol.IsTransfer(request.Command) && indexSnapshotTransfer is not null
                ? await indexSnapshotTransfer(request, pipe, WriteAsync, work.ReportProgress, work.Token).ConfigureAwait(false)
                : PortableWorkspaceProtocol.IsCommand(request.Command) && portableTransfer is not null
                ? await portableTransfer(request, pipe, WriteAsync, work.ReportProgress, work.Token).ConfigureAwait(false)
                : await (authenticated ? dispatchMcp! : dispatch)(request, work.Token).ConfigureAwait(false);
            mcpStatus = response as Search.Application.IMcpReadReply;
            if (request.Command == "preview")
            {
                var currentPreview = request.Payload.Deserialize<PreviewRequest>(Protocol.Json) ?? throw new InvalidDataException("预览请求无效。");
                PreviewLayoutContract.Validate(response as PreviewResponse ?? throw new InvalidDataException("返回的预览无法确认。"), currentPreview);
            }
            await StopProgressAsync().ConfigureAwait(false);
            RpcResponse final;
            if (request.Command == "navigateHits")
            {
                var selection = request.Payload.Deserialize<HitNavigationRequest>(Protocol.Json)
                    ?? throw new InvalidDataException("位置查找信息无效。");
                var page = response as HitNavigationResponse ?? throw new InvalidDataException("返回的文件位置无法确认。");
                final = FitNavigationResponse(request.RequestId, selection, page, work.Token);
            }
            else if (request.Command == "preview" && request.Payload.Deserialize<PreviewRequest>(Protocol.Json) is { ExpectedLayoutHash: not null } preview)
            {
                var content = response as PreviewResponse ?? throw new InvalidDataException("返回的预览无法确认。");
                final = VerifiedPreviewResponse(request.RequestId, preview, content, work.Token);
            }
            else final = new RpcResponse(request.RequestId, true, mcpStatus is null ? JsonSerializer.SerializeToElement(response, Protocol.Json) : mcpStatus.SerializeValidated());
            await WriteAsync(final, work.Token).ConfigureAwait(false);
            return false;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            await StopProgressAsync().ConfigureAwait(false);
            if (request is not null)
            {
                try
                {
                    using var replyDeadline = CancellationTokenSource.CreateLinkedTokenSource(hostStopping);
                    replyDeadline.CancelAfter(TimeSpan.FromSeconds(2));
                    var replyToken = work?.Token.IsCancellationRequested == true ? replyDeadline.Token : work?.Token ?? header.Token;
                    var cleanupFailure = ReadsSource(request.Command) && HasReadCleanupFailure(error);
                    var readTimeout = !cleanupFailure && ReadsSource(request.Command) && error is OperationCanceledException &&
                        work?.DeadlineReached == true && !hostStopping.IsCancellationRequested;
                    var message = cleanupFailure ? "读取资源未能安全结束，请检查后重新打开。" : readTimeout ? "等待超时，请稍后重试。" :
                        error is Search.Application.McpAccessDeniedException ? "AI 接入尚未启用或当前任务未授权。" : safeMessage(error);
                    message = Search.Application.LegacySnapshotCleanup.AddToFailureReason(message, error);
                    var reply = new RpcResponse(request.RequestId, false, JsonSerializer.SerializeToElement(false),
                        request.ProtocolVersion != Protocol.Version ? "ProtocolMismatch" : cleanupFailure ? "ReadCleanupFailed" : readTimeout ? "ReadTimeout" : error is Search.Application.StartCommandCanceledException ? "StartCancelled" : error is ReadRequestBusyException or Search.Application.RecheckBusyException ? "ReadBusy" :
                        error is Search.Application.ResultAnnotationConflictException ? "AnnotationConflict" :
                        error is RuleTextPreservationException && request.Command is ("saveRules" or "saveRulesWithText") ? RuleTextPreservationException.Code :
                        error is Search.Application.InvalidExclusionPathException ? "ExclusionUnavailable" :
                        error is Search.Application.McpAccessDeniedException ? "McpNotAuthorized" :
                        error is ArgumentException ? "InvalidInput" : "OperationFailed", message);
                    await WriteAsync(reply, replyToken).ConfigureAwait(false);
                }
                catch (IOException) { }
                catch (OperationCanceledException) { }
                catch (ObjectDisposedException) { }
            }
            return false;
        }
        finally
        {
            try { await StopProgressAsync().ConfigureAwait(false); }
            finally
            {
                try
                {
                    monitorStopping.Cancel();
                    if (disconnected is not null) await disconnected.ConfigureAwait(false);
                }
                finally
                {
                    try { work?.Dispose(); }
                    finally { if (admittedRead) readSlots.Release(); }
                }
            }
        }

        async Task StopProgressAsync()
        {
            progressStopping.Cancel();
            if (progress is null) return;
            try { await progress.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            catch (IOException) { work?.Cancel(); }
        }

        async Task WriteAsync(RpcResponse response, CancellationToken token)
        {
            await writes.WaitAsync(token).ConfigureAwait(false);
            try
            {
                if (!frameSafe) throw new IOException("响应已中断，连接无法继续写入。");
                // Send admission only: revocation cannot retract bytes once a write has begun.
                if (response.Ok) mcpStatus?.ValidateForSend();
                var tracked = new TrackedFrameStream(pipe);
                try { await Frames.WriteAsync(tracked, response, token).ConfigureAwait(false); }
                catch { if (tracked.Started) frameSafe = false; throw; }
            }
            finally { writes.Release(); }
        }
    }

    internal static bool HasReadCleanupFailure(Exception error)
    {
        var pending = new Stack<Exception>(); var seen = new HashSet<Exception>(ReferenceEqualityComparer.Instance);
        pending.Push(error);
        while (pending.TryPop(out var current))
        {
            if (!seen.Add(current) || seen.Count > 64) return true;
            if (current.Data.Contains("ReadCleanupFailure") || current.GetType().Name.Contains("ReadCleanup", StringComparison.Ordinal)) return true;
            if (current is AggregateException aggregate)
                foreach (var child in aggregate.InnerExceptions)
                {
                    if (pending.Count + seen.Count >= 64) return true;
                    pending.Push(child);
                }
            else if (current.InnerException is { } inner) pending.Push(inner);
        }
        return false;
    }

    internal static RpcResponse VerifiedPreviewResponse(string id, PreviewRequest request, PreviewResponse content, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        PreviewLayoutContract.Validate(content, request);
        var result = new RpcResponse(id, true, JsonSerializer.SerializeToElement(content, Protocol.Json));
        if (JsonSerializer.SerializeToUtf8Bytes(result, Protocol.Json).Length > Protocol.MaxFrameBytes)
            throw new InvalidDataException("预览内容过大，请重试。");
        token.ThrowIfCancellationRequested();
        return result;
    }

    internal static RpcResponse FitNavigationResponse(string id, HitNavigationRequest selection, HitNavigationResponse page, CancellationToken token)
    {
        HitNavigationContract.Validate(page, selection);
        token.ThrowIfCancellationRequested();
        var full = Envelope(page);
        if (Fits(full)) return full;
        if (page.Locations.Length <= 1) throw new InvalidDataException("单个匹配位置过大，无法显示。");
        token.ThrowIfCancellationRequested();
        var almostFull = Envelope(Take(page.Locations.Length - 1));
        if (Fits(almostFull)) return almostFull;
        var lower = 1; var upper = page.Locations.Length - 2;
        RpcResponse? best = null;
        while (lower <= upper)
        {
            token.ThrowIfCancellationRequested();
            var count = lower + (upper - lower) / 2;
            var envelope = Envelope(Take(count));
            if (Fits(envelope)) { best = envelope; lower = count + 1; }
            else upper = count - 1;
        }
        return best ?? throw new InvalidDataException("单个匹配位置过大，无法显示。");

        HitNavigationResponse Take(int count) => selection.Backward
            ? page with { Locations = page.Locations[^count..], HasPrevious = true,
                FirstOrdinal = page.FirstOrdinal + (page.Locations.Length - count) }
            : page with { Locations = page.Locations[..count], HasNext = true };
        RpcResponse Envelope(HitNavigationResponse value) => new(id, true, JsonSerializer.SerializeToElement(value, Protocol.Json));
        static bool Fits(RpcResponse value) => JsonSerializer.SerializeToUtf8Bytes(value, Protocol.Json).Length <= Protocol.MaxFrameBytes;
    }

    private static async Task ReportReadWaitAsync(string id, ReadWaitWorkBudget budget, Func<RpcResponse, CancellationToken, Task> write,
        TimeSpan interval, CancellationToken stopping, bool readingProgress)
    {
        long reported = 0;
        try
        {
            while (true)
            {
                await Task.Delay(interval, stopping).ConfigureAwait(false);
                var waiting = readingProgress ? budget.IsWaiting : budget.HasReadWait;
                var version = readingProgress ? budget.ProgressVersion : 0;
                if (!waiting && (!readingProgress || version <= reported)) continue;
                // The shared writer forbids another frame if cancellation interrupts this one.
                await write(new RpcResponse(id, true, JsonSerializer.SerializeToElement<object?>(null),
                    WaitingForReadBudget: waiting, ReadingProgress: !waiting), budget.Token).ConfigureAwait(false);
                if (readingProgress) reported = version;
            }
        }
        catch (IOException) { budget.Cancel(); throw; }
        catch (ObjectDisposedException) { budget.Cancel(); throw; }
    }

    private static async Task MonitorDisconnectAsync(Stream pipe, ReadWaitWorkBudget budget, CancellationToken token)
    {
        try { _ = await pipe.ReadAsync(new byte[1], token).ConfigureAwait(false); budget.Cancel(); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (IOException) { budget.Cancel(); }
        catch (ObjectDisposedException) { if (!token.IsCancellationRequested) budget.Cancel(); }
    }

    private sealed class TrackedFrameStream(Stream inner) : Stream
    {
        internal bool Started { get; private set; }
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Started = true;
            await inner.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
        }
        public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);
        public override void Write(byte[] buffer, int offset, int count)
        { Started = true; inner.Write(buffer, offset, count); }
        public override void Flush() => inner.Flush();
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => inner.CanWrite;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}

internal sealed class ReadRequestBusyException() : Exception("当前有较多文件正在读取，请稍后重试。") { }

