using System.Security.Cryptography;
using System.Text.Json;
using Search.Contracts;
using Search.Application;
using Search.Infrastructure.Persistence;

namespace Search.CoreHost;

// Optional, immutable packages stay outside the live result database. The
// ordinary host session owns admission, cancellation, progress and frame writes.
internal sealed class PortableWorkspaceRpcSession(PortableWorkspaceFileStore files, IResultStore? sourceStore = null,
    PortableWorkspaceViews? views = null, JobCoordinator? coordinator = null)
{
    internal async Task<object> RunAsync(RpcRequest request, Stream pipe,
        Func<RpcResponse, CancellationToken, Task> send, Action progress, CancellationToken token)
    {
        switch (request.Command)
        {
            case "portableViewOpen":
            {
                var open = PortableWorkspaceProtocol.Read<PortableViewOpen>(request.Payload);
                return await RequiredViews().OpenAsync(open, token, _ => progress()).ConfigureAwait(false);
            }
            case "portableViewClose":
            {
                var close = PortableWorkspaceProtocol.Read<PortableViewClose>(request.Payload);
                return new PortableViewClosed(close.ViewId, RequiredViews().Close(close.ViewId));
            }
            case "portableViewSession":
            {
                var session = RequiredViews().ReadSession(PortableWorkspaceProtocol.Read<PortableViewSession>(request.Payload), token);
                var bytes = PortableWorkspaceArchive.EncodeRecord(new() { Kind = "session", Session = session });
                return await SendBinaryAsync(bytes, request.RequestId, send, progress, token).ConfigureAwait(false);
            }
            case "portableViewSelection":
                return RequiredViews().ReadSelection(PortableWorkspaceProtocol.Read<PortableViewSelection>(request.Payload), token);
            case "portableViewOrderedRows":
            {
                var ordered = RequiredViews().ReadOrderedPage(PortableWorkspaceProtocol.Read<PortableOrderedPageRequest>(request.Payload), token);
                var page = ordered.Page;
                var groups = Enum.GetValues<IssueGroup>();
                var bytes = JsonSerializer.SerializeToUtf8Bytes(new
                {
                    ordered.Sort, ordered.Descending, ordered.StartAtSequence,
                    page.ViewId, page.JobId, page.AfterSequence, page.IncludeHistory, page.Filter, page.StoredCount, page.NextSequence,
                    Items = page.Items.Select(row => new
                    {
                        row.Role, row.Annotation, SortKey = PortableViewOrder.Key(row.Item, ordered.Sort),
                        IssueGroups = row.Role == PortableResultRole.Snapshot
                            ? groups.Where(group => IssueGroupFilter.Contains(row.Item, group)).Select(group => group.ToString()).ToArray()
                            : null,
                        Item = new
                        {
                            row.Item.Id, row.Item.JobId, row.Item.Sequence, row.Item.Path, row.Item.DisplayPath,
                            row.Item.Name, row.Item.LegacyMailName, row.Item.Extension, row.Item.IsDirectory, row.Item.Size, row.Item.Modified,
                            row.Item.CreatedUtc, row.Item.AccessedUtc, row.Item.Match, row.Item.SourceHash, row.Item.Coverage,
                            row.Item.Reason, row.Item.Provider, row.Item.ChangedDuringRead, row.Item.MatchCount,
                            RecheckFrom = row.Item.Recheck?.FromSequence, LocationCount = row.Item.Locations.Length,
                            Locations = row.Item.Locations.Take(200).Select(hit => new { hit.Offset, hit.Length, hit.Word }),
                            row.Item.CountComplete, row.Item.RuleResults, Deferred = row.Item.DeferredSearch is not null,
                            LayoutV2 = row.Item.ScanLayoutIdentity?.StartsWith("v2:", StringComparison.Ordinal) == true,
                            CountKey = PortableViewOrder.Key(row.Item, "count")
                        }
                    })
                }, Protocol.Json);
                if (bytes.Length > PortableViewContract.MaximumPageBytes) throw new InvalidDataException("只读会话分页超出容量。");
                return await SendBinaryAsync(bytes, request.RequestId, send, progress, token).ConfigureAwait(false);
            }
            case "portableViewOrderedPage":
            {
                var page = RequiredViews().ReadOrderedPage(PortableWorkspaceProtocol.Read<PortableOrderedPageRequest>(request.Payload), token);
                var bytes = JsonSerializer.SerializeToUtf8Bytes(page, Protocol.Json);
                if (bytes.Length > PortableViewContract.MaximumPageBytes) throw new InvalidDataException("只读会话分页超出容量。");
                return await SendBinaryAsync(bytes, request.RequestId, send, progress, token).ConfigureAwait(false);
            }
            case "portableViewPage":
            case "portableViewRows":
            {
                var page = RequiredViews().ReadPage(PortableWorkspaceProtocol.Read<PortableViewPageRequest>(request.Payload), token);
                var bytes = request.Command == "portableViewRows"
                    ? JsonSerializer.SerializeToUtf8Bytes(new
                    {
                        page.ViewId, page.JobId, page.AfterSequence, page.IncludeHistory, page.Filter, page.StoredCount, page.NextSequence,
                        Items = page.Items.Select(row => new { row.Role, row.Annotation, Item = new { row.Item.Id, row.Item.JobId, row.Item.Sequence,
                            row.Item.Path, row.Item.DisplayPath, row.Item.Match, row.Item.SourceHash } })
                    }, Protocol.Json)
                    : JsonSerializer.SerializeToUtf8Bytes(page, Protocol.Json);
                if (bytes.Length > PortableViewContract.MaximumPageBytes) throw new InvalidDataException("只读会话分页超出容量。");
                return await SendBinaryAsync(bytes, request.RequestId, send, progress, token).ConfigureAwait(false);
            }
            case "portableCreate":
            {
                var command = PortableWorkspaceExportContract.Copy(PortableWorkspaceProtocol.Read<PortableWorkspaceExportCommand>(request.Payload));
                using var snapshot = Capture(command, progress, token);
                return await PublishAsync(command, snapshot, progress, token).ConfigureAwait(false);
            }
            case "portableCreateAll":
                return await SaveFinishedJobsAsync(PortableWorkspaceProtocol.Read<PortableFinishedJobs>(request.Payload), progress, token).ConfigureAwait(false);
            case "portableImport":
            {
                var begin = PortableWorkspaceProtocol.Read<PortableUploadBegin>(request.Payload);
                PortableWorkspaceProtocol.Validate(begin);
                using var input = new PortableUploadReadStream(pipe, begin, cancellation =>
                    send(new RpcResponse(request.RequestId, true,
                        JsonSerializer.SerializeToElement(new PortableUploadReady(begin.OperationId, true), Protocol.Json)), cancellation), progress);
                var saved = await files.ImportAsync(begin.OperationId, input, token).ConfigureAwait(false);
                var result = new PortableUploadReceipt(saved, input.Receipt
                    ?? throw new InvalidDataException("会话上传回执缺失。"));
                PortableWorkspaceProtocol.ValidateUploadReceipt(result, begin.OperationId, result.Transfer);
                return result;
            }
            case "portableImportReceipt":
            {
                var selection = PortableWorkspaceProtocol.Read<PortableWorkspaceCommand>(request.Payload);
                PortableWorkspaceProtocol.Validate(selection);
                if (selection.Stamp is not null) throw new ArgumentException("恢复保存回执不接受目录快照。");
                var receipt = await files.ReadReceiptAsync(selection.Id, token, _ => progress()).ConfigureAwait(false);
                PortableWorkspaceProtocol.ValidateReceipt(receipt, selection.Id);
                return receipt;
            }
            case "portableList":
            {
                PortableWorkspaceProtocol.Empty(request.Payload);
                var entries = files.List(token);
                PortableWorkspaceProtocol.ValidateList(entries);
                return new PortableWorkspaceList(entries);
            }
            case "portableCopy":
            {
                var selection = PortableWorkspaceProtocol.Read<PortableWorkspaceCommand>(request.Payload);
                PortableWorkspaceProtocol.Validate(selection);
                using var output = new ArchiveTransferStream(request.RequestId, async (frame, cancellation) =>
                {
                    await send(frame, cancellation).ConfigureAwait(false);
                    progress();
                }, PortableWorkspaceContract.MaximumBytes);
                using var hashing = new HashingOutput(output);
                var integrity = await files.CopyVerifiedAsync(selection.Id, hashing, selection.Stamp, token, _ => progress()).ConfigureAwait(false);
                if (output.Length != integrity.Bytes) throw new InvalidDataException("会话交接长度无法确认。");
                return new ArchiveTransferFrame(output.Length, Receipt: hashing.Complete());
            }
            default: throw new ArgumentException("不支持此会话文件操作。");
        }
    }

    private async Task<PortableWorkspaceImportReceipt> SaveFinishedJobsAsync(PortableFinishedJobs request, Action progress, CancellationToken token)
    {
        var jobs = coordinator ?? throw new NotSupportedException("当前组件不支持保存已完成任务。");
        var store = sourceStore ?? throw new NotSupportedException("当前组件不支持保存来源结果。");
        PortableWorkspaceExportContract.Validate(request);

        var sessions = new List<PortableSessionExport>(request.Jobs.Length);
        long total = 0;
        foreach (var selected in request.Jobs)
        {
            var job = store.GetJob(selected.JobId, token);
            if (job is null || job.Id != selected.JobId || job.Started != selected.Started ||
                job.Status is not (JobStatus.Completed or JobStatus.CompletedWithIssues))
                throw new InvalidDataException("原任务身份已变化或尚未完成，请刷新历史后重试。");
            // Keep the archive's normal-scan compatible all-records presentation.
            var query = selected.View is { } view
                ? view.Query with { PageSize = 1 }
                : new PageRequest(job.Id, job.LastSequence, PageSize: 1, Sort: "sequence", IncludeAll: true);
            // Preserve the established archive vocabulary for ordinary scans.
            if (query.View == ResultView.All && !job.Request.IsRuleTrial)
                query = query with { View = ResultView.Legacy, IncludeAll = true, IssuesOnly = false };
            var boundary = query.Boundary!.Value;
            if (boundary > job.LastSequence)
                throw new InvalidDataException("保存的扫描边界超出原任务结果。");
            var page = store.Query(query, token);
            if (page.Boundary != boundary || page.Total < 0 || page.Total > PortableWorkspaceContract.MaximumRecords - total ||
                !ResultAnnotationFilters.ResponseMatches(query.AnnotationFilter, page.AnnotationBoundary) ||
                selected.View is { } expected && page.Total != expected.ExpectedCount)
                throw new InvalidDataException("保存范围的结果数量或标记边界和原视图不一致。");
            total += page.Total;
            sessions.Add(new(job.Id, boundary, selected.View is null ? ResultScopeKind.All : ResultScopeKind.Filtered,
                page.Total, null, query, false, null)
            {
                IncludeAnnotations = request.IncludeAnnotations, AnnotationBoundary = query.AnnotationFilter?.Boundary
            });
            progress();
        }

        var scopeIds = new List<string>();
        PortableWorkspaceExportSnapshot? snapshot = null;
        try
        {
            PortableWorkspaceExportCommand command;
            try
            {
                for (var i = 0; i < sessions.Count; i++)
                {
                    var session = sessions[i];
                    if (session.ExpectedCount == 0) continue;
                    var definition = PortableWorkspaceExportContract.Definition(session);
                    var fingerprint = ResultScopeContract.Seed(definition);
                    var id = Guid.NewGuid().ToString("N");
                    scopeIds.Add(id);
                    var expected = ResultScopeContract.Reference(id, definition, fingerprint);
                    if (jobs.BeginResultScope(new(id, definition, fingerprint), token).Scope != expected ||
                        jobs.SealResultScope(new(id), token) != expected)
                        throw new InvalidDataException("保存结果的冻结范围无法确认。");
                    sessions[i] = session with { Scope = expected };
                    progress();
                }
                command = new(request.OperationId, PortableWorkspaceKind.Workspace, sessions[0].JobId, sessions.ToArray());
                snapshot = Capture(command, progress, token);
            }
            finally
            {
                await ReleaseSaveScopesAsync(jobs, scopeIds).ConfigureAwait(false);
            }
            return await PublishAsync(command, snapshot, progress, token).ConfigureAwait(false);
        }
        finally { snapshot?.Dispose(); }
    }

    private static async Task ReleaseSaveScopesAsync(JobCoordinator jobs, List<string> ids)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var failures = new List<Exception>();
        foreach (var id in ids)
        {
            try
            {
                var receipt = StartControlContract.Validate(jobs.CancelStart(id), id);
                while (receipt.State is StartReceiptState.Preparing or StartReceiptState.Cancelling)
                {
                    await Task.Delay(100, deadline.Token).ConfigureAwait(false);
                    receipt = StartControlContract.Validate(jobs.GetStartReceipt(id, deadline.Token), id);
                }
                if (receipt.State != StartReceiptState.Cancelled) throw new IOException("临时保存范围的回收状态未确认。");
            }
            catch (Exception error) when (error is not OutOfMemoryException) { failures.Add(error); }
        }
        if (failures.Count != 0) throw new IOException("临时保存范围回收未完成，会话没有发布。", new AggregateException(failures));
    }

    private PortableWorkspaceExportSnapshot Capture(PortableWorkspaceExportCommand command, Action progress, CancellationToken token)
    {
        if (sourceStore is not IResultScopeStore scopes || sourceStore is not IPortableResultSource versions)
            throw new NotSupportedException("当前组件不支持保存来源结果。");
        return PortableWorkspaceStaging.CaptureNative(command, sourceStore, scopes, versions, DateTimeOffset.UtcNow, token, _ => progress());
    }

    private async Task<PortableWorkspaceImportReceipt> PublishAsync(PortableWorkspaceExportCommand command,
        PortableWorkspaceExportSnapshot snapshot, Action progress, CancellationToken token)
    {
        var saved = await files.SaveAsync(command.OperationId, snapshot, token, _ => progress()).ConfigureAwait(false);
        PortableWorkspaceExportContract.ValidateReceipt(saved, command);
        return saved;
    }

    private PortableWorkspaceViews RequiredViews() => views ?? throw new NotSupportedException("当前组件不支持只读会话视图。");

    private static async Task<ArchiveTransferFrame> SendBinaryAsync(byte[] bytes, string requestId,
        Func<RpcResponse, CancellationToken, Task> send, Action progress, CancellationToken token)
    {
        using var output = new ArchiveTransferStream(requestId, async (frame, cancellation) =>
        {
            await send(frame, cancellation).ConfigureAwait(false);
            progress();
        }, bytes.Length);
        await output.WriteAsync(bytes.AsMemory(), token).ConfigureAwait(false);
        return new ArchiveTransferFrame(bytes.Length, Receipt: new(bytes.Length, Convert.ToHexString(SHA256.HashData(bytes))));
    }

    private sealed class HashingOutput(Stream output) : Stream
    {
        private readonly IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        private long length;
        private bool completed;
        internal ArchiveTransferReceipt Complete()
        {
            if (completed) throw new InvalidOperationException("会话交接已结束。");
            completed = true;
            return new(length, Convert.ToHexString(hash.GetHashAndReset()));
        }
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => !completed;
        public override long Length => length;
        public override long Position { get => length; set => throw new NotSupportedException(); }
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token = default)
        {
            if (completed) throw new InvalidOperationException("会话交接已结束。");
            await output.WriteAsync(buffer, token).ConfigureAwait(false);
            hash.AppendData(buffer.Span); length += buffer.Length;
        }
        protected override void Dispose(bool disposing) { if (disposing) hash.Dispose(); base.Dispose(disposing); }
        public override void Flush() { }
        public override Task FlushAsync(CancellationToken token) => Task.CompletedTask;
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
