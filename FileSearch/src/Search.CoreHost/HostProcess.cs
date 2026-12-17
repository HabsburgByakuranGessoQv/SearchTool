using System.IO.Pipes;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text.Json;
using Search.Application;
using Search.Application.Indexing;
using Search.Client;
using Search.Client.ConditionFiles;
using Search.Contracts;
using Search.Infrastructure.Discovery;
using Search.Infrastructure.Indexing;
using Search.Infrastructure.Persistence;
using Search.Infrastructure.Reading;
using Search.Infrastructure.Runtime;

namespace Search.CoreHost;

public static class HostProcess
{
    private sealed record RuleTextExamplePairRequest(RuleTextRowTrialRequest Context, string? Path);
    private sealed record RuleTextExamplesRequest(RuleTextRowTrialRequest Context, string Operation, string? Path);
    private sealed record DesktopConditionInput(ScanRequest Request, DynamicLocationDefinition DynamicLocations,
        ConditionLocationSpelling? Location, string ApplicationFolder, string WorkingDirectory, string? Within, string[] ProtectedPaths);
    private sealed record DesktopLocationPreviewInput(string? Expression, FolderExpressionMode FolderMode,
        ConditionLocationSpelling? Location, string ApplicationFolder, string WorkingDirectory, string? Within, string[] ProtectedPaths);
    private sealed record DesktopLocationListInput(DesktopLocationListKind? Kind, string? Path, string? Sha256,
        ConditionLocationSpelling Location, string ApplicationFolder, string WorkingDirectory, string? Within, string[] ProtectedPaths);

    private static object DecodeDesktopScanConditions(byte[] bytes)
    {
        var (conditions, definition, location) = DesktopConditionsEnvelope.UnwrapWithLocation(bytes);
        var request = SavedScanConditions.Decode(conditions);
        var canUseConcrete = definition.IsEmpty && (location is null || location.MatchesConcrete(request));
        return new { request, dynamicLocations = definition, location, canUseConcrete };
    }

    private static byte[] EncodeDesktopScanConditions(JsonElement payload)
    {
        var request = payload.GetProperty("request").Deserialize<ScanRequest>(Protocol.Json)!;
        var definition = payload.GetProperty("dynamicLocations").Deserialize<DynamicLocationDefinition>(Protocol.Json)!;
        var location = payload.GetProperty("location").Deserialize<ConditionLocationSpelling>(Protocol.Json);
        return DesktopConditionsEnvelope.Wrap(SavedScanConditions.Encode(request), definition, location);
    }

    private static async Task<ScanRequest> ResolveDesktopConditionLocations(JsonElement payload, string dataDirectory, CancellationToken token,
        PersistentLocationFilter[]? publicGroups = null)
    {
        var input = payload.Deserialize<DesktopConditionInput>(Protocol.Json)
            ?? throw new ArgumentException("动态位置定义无效。");
        if (input.ProtectedPaths is not { Length: <= 16 } || input.Within is null && input.ProtectedPaths.Length == 0)
            throw new ArgumentException("动态位置的授权范围无效。");
        var request = input.Request.ResultScope is null
            ? SavedScanConditions.Decode(SavedScanConditions.Encode(input.Request))
            : RequestSnapshot.PrepareTemplate(input.Request);
        return await DesktopConditionLocations.ResolveAsync(request, input.DynamicLocations, input.Location,
            ScanPathInput.ConcretePath(input.ApplicationFolder), ScanPathInput.ConcretePath(input.WorkingDirectory),
            input.Within is null ? null : ScanPathInput.ConcretePath(input.Within),
            input.ProtectedPaths.Select(ScanPathInput.ConcretePath).ToArray(), dataDirectory, token, publicGroups).ConfigureAwait(false);
    }

    private sealed record ConditionSourcesInput(DynamicLocationDefinition DynamicLocations,
        string ApplicationFolder, string? Within, string[] ProtectedPaths);

    // Read-only. The editor pins every returned list by handle and verifies
    // its digest before publishing. Never return partial recursive sources.
    private static async Task<object> ReadDesktopConditionSources(JsonElement payload, string directory, CancellationToken token)
    {
        var input = payload.Deserialize<ConditionSourcesInput>(Protocol.Json);
        if (input is not { ProtectedPaths.Length: <= 16 } || input.Within is null && input.ProtectedPaths.Length == 0)
            throw new ArgumentException("位置清单的授权范围无效。");
        var definition = DynamicLocationDefinition.Copy(input.DynamicLocations);
        var protectedPaths = input.ProtectedPaths.Select(ScanPathInput.ConcretePath).ToArray();
        var access = new ConditionLocationAccess(input.Within is null ? null : ScanPathInput.ConcretePath(input.Within),
            [..protectedPaths, directory], ScanPathInput.ConcretePath(input.ApplicationFolder));
        var groups = new PersistentLocationFiltersFile(directory).Load().Groups.Where(group => group.Enabled).ToArray();
        var lists = definition.Sources.Concat(PersistentLocationFilters.DynamicSources(groups))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var expression = PersistentLocationFilters.MixedExpression(groups, definition.Mixed?.Expression, definition.FolderMode);
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var segment in PersistentLocationFilters.SegmentedDefinitions(groups)) paths.Add(segment.Anchor);
        if (definition.Segmented is { } own) paths.Add(own.Anchor);
        LocationListSource[] sources = [];
        if (lists.Length != 0 || expression is not null)
        {
            var read = await LocationListReader.ReadCombinedRangesAsync(lists, expression, definition.FolderMode, access, token)
                .ConfigureAwait(false);
            if (read.Issues.Length != 0)
                throw new DesktopConditionLocationException("无法完整确认动态范围及间接清单来源，未保存条件。");
            paths.UnionWith(read.Included);
            paths.UnionWith(read.Excluded);
            sources = read.Sources;
        }
        token.ThrowIfCancellationRequested();
        if (paths.Count > 8192) throw new ArgumentException("保护范围过多，未保存条件。");
        return new { paths, sources };
    }

    private static async Task<object> PreviewDesktopLocationExpression(JsonElement payload, string dataDirectory, CancellationToken token)
    {
        var input = payload.Deserialize<DesktopLocationPreviewInput>(Protocol.Json)
            ?? throw new ArgumentException("位置和范围无效。");
        if (input.ProtectedPaths is not { Length: <= 16 } || input.Within is null && input.ProtectedPaths.Length == 0)
            throw new ArgumentException("位置预览的授权范围无效。");
        if (input.Location is null && string.IsNullOrWhiteSpace(input.Expression))
            throw new ArgumentException("请填写至少一个位置或过滤条件。");
        var read = await DesktopConditionLocations.PreviewAsync(input.Expression, input.FolderMode, input.Location,
            ScanPathInput.ConcretePath(input.ApplicationFolder), ScanPathInput.ConcretePath(input.WorkingDirectory),
            input.Within is null ? null : ScanPathInput.ConcretePath(input.Within),
            input.ProtectedPaths.Select(ScanPathInput.ConcretePath).ToArray(), dataDirectory, token).ConfigureAwait(false);
        return new { read.Included, read.Excluded, read.FolderFilter };
    }

    private static async Task<object> DesktopLocationList(string command, JsonElement payload, string directory, CancellationToken token)
    {
        var input = payload.Deserialize<DesktopLocationListInput>(Protocol.Json);
        if (input is not { Kind: { } kind, Location: not null, ProtectedPaths.Length: <= 16 } || !Enum.IsDefined(kind) ||
            input.Within is null && input.ProtectedPaths.Length == 0)
            throw new ArgumentException("位置清单的操作或授权范围无效。");
        var application = ScanPathInput.ConcretePath(input.ApplicationFolder);
        var working = ScanPathInput.ConcretePath(input.WorkingDirectory);
        var within = input.Within is null ? null : ScanPathInput.ConcretePath(input.Within);
        var protectedPaths = input.ProtectedPaths.Select(ScanPathInput.ConcretePath).ToArray();
        var access = new ConditionLocationAccess(within, [..protectedPaths, directory], application);
        token.ThrowIfCancellationRequested();
        if (command == "readDesktopLocationList")
        {
            var source = ScanPathInput.ConcretePath(input.Path ?? "");
            try { return await DesktopLocationLists.ImportAsync(kind, source, input.Location, access, working, token).ConfigureAwait(false); }
            catch (IOException error) when (error is not DesktopConditionLocationException)
            { throw new DesktopConditionLocationException(error.Message, error); }
        }

        var bytes = DesktopLocationLists.Format(kind, input.Location, access, working);
        var sha256 = DesktopLocationLists.Digest(bytes);
        if (command == "prepareDesktopLocationListSave")
            return new { sha256, initialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments) };
        if (!string.Equals(sha256, input.Sha256, StringComparison.Ordinal))
            throw new ArgumentException("位置清单已变化，请重新选择保存位置。");
        var target = ScanPathInput.ConcretePath(input.Path ?? "");
        var exportWithin = within is null ? null : Path.GetFullPath("../exports", within);
        new ConditionLocationAccess(exportWithin, [..protectedPaths, directory, application], application).Check(target);
        try { await DesktopLocationLists.SaveAsync(target, bytes, directory, application, token).ConfigureAwait(false); }
        catch (IOException error) when (error is not DesktopConditionLocationException)
        { throw new DesktopConditionLocationException(error.Message, error); }
        return new { sha256 };
    }

    internal static async Task<object> PreparePublicLocationFilters(JsonElement payload, string dataDirectory, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var groups = new PersistentLocationFiltersFile(dataDirectory).Load().Groups.Where(group => group.Enabled).ToArray();
        return groups.Length == 0 ? false : await ResolveDesktopConditionLocations(payload, dataDirectory, token, groups).ConfigureAwait(false);
    }

    public static async Task<int> RunAsync(string[] args, string? readerAssets = null)
    {
        if (args.Length == 3 && args[0] == "--prepare-reader" && args[1] == "--data" && !string.IsNullOrWhiteSpace(args[2]))
            return await ReaderRecoveryCommand.RunAsync(args[2], readerAssets);

        var desktopSeedExpected = args.Length == 3 && args[0] == "--data" && args[2] == "--desktop-seed";
        if (args.Length != 0 && ((!desktopSeedExpected && args.Length != 2) || args[0] != "--data" ||
            string.IsNullOrWhiteSpace(args[1]) || args[1].StartsWith("--", StringComparison.Ordinal)))
        {
            Console.Error.WriteLine("启动参数不正确。");
            return 2;
        }
        var directory = args.Length == 0 ? LocalEndpoint.DefaultDataDirectory : args[1];
        try
        {
            directory = LocalEndpoint.ValidateDataDirectory(directory);
            Directory.CreateDirectory(directory);
        }
        catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine(error is ArgumentException ? error.Message.Split(['\r', '\n'])[0] : "无法写入数据位置，请检查文件夹权限和剩余空间。");
            return 2;
        }
        FileStream writerLock;
        try { writerLock = new FileStream(Path.Combine(directory, "writer.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException) { return 2; }
        var host = new HostResources(writerLock);
        HostResources.Retained = host;
        try
        {
        SqliteResultStore store;
        host.SafeToFinalize = false;
        try { store = host.Store = new SqliteResultStore(directory); host.SafeToFinalize = true; }
        catch (IncompatibleStoreException)
        {
            host.SafeToFinalize = true;
            Console.Error.WriteLine(HostStartupFailure.IncompatibleStoreMessage);
            return HostStartupFailure.IncompatibleStoreExitCode;
        }
        catch (UnknownStoreException)
        {
            host.SafeToFinalize = true;
            Console.Error.WriteLine(HostStartupFailure.UnknownStoreMessage);
            return HostStartupFailure.UnknownStoreExitCode;
        }
        catch (StorePathValidationException error)
        {
            host.SafeToFinalize = true;
            Console.Error.WriteLine(error);
            return HostStartupFailure.StorePathExitCode;
        }
        host.Store = store;
        var stopping = host.Stopping = new CancellationTokenSource();
            var linkedSources = host.LinkedSources = new LinkedSourceRuntime(stopping.Token);
            var readLimits = host.ReadLimits = new SourceReadLimiter();
            var wordLists = new LocalWordListReader(readLimits);
            var fileHasher = new LocalFileHasher(readLimits);
            var execution = host.Execution = new WindowsScanExecution(readLimits);
            var reader = host.Reader = new LocalContentReader(assetsDirectory: readerAssets, temporaryRoot: null, sourceReadLimiter: readLimits, enableAsciiEarly: true, dataDirectory: directory, writerLock: writerLock);
            linkedSources.ConfigureAssets(reader);
            var indexes = host.Indexes = new BodyIndexManager(directory,
                new BodyIndexBuilder(new FileDiscovery(), new LocalIndexSourceReader(reader, fileHasher),
                    new LocalIndexContainerReader(reader as IArchiveContentReader, reader as IMailAttachmentContentReader)));
            var indexAcceleration = BodyIndexScanAcceleration.ForSelection(() => indexes.SelectedIndexes,
                new LocalIndexSourceVerifier(fileHasher), () => indexes.Enabled, indexes.CanUseSnapshot);
            var indexQueries = new BodyIndexQueryExecutor(new FileDiscovery(), reader, indexAcceleration,
                () => indexes.SelectedIndexes, indexes.CanUseSnapshot, fileHasher, execution);
            var coordinator = host.Coordinator = new JobCoordinator(store, new FileDiscovery(), reader, wordLists, fileHasher, execution)
            { IndexAcceleration = indexAcceleration, LinkedScans = linkedSources };
            var documentCache = host.DocumentCache = new DocumentSnapshotCache(coordinator);
            var portableStore = new PortableWorkspaceFileStore(directory);
            using var portableViews = new PortableWorkspaceViews(portableStore);
            var portableFiles = new PortableWorkspaceRpcSession(portableStore, store, portableViews, coordinator);
            var rulePackages = new RulePackageRpc(directory, coordinator.GetRuleSnapshot, SaveRules);
            var mcpReads = new McpSessionRegistry();
            var slots = host.Slots = new SemaphoreSlim(16);
            var readSlots = host.ReadSlots = new SemaphoreSlim(8);

            var readerRequests = new ReaderRequestDrain();
            Task<bool>? readerClose = null;
            Task? portableViewClose = null;
            var readerClosed = false;
            Exception? asynchronousPipelineFailure = null;
            McpHostOwner? mcpOwner = null;
            if (desktopSeedExpected)
            {
                try
                {
                    mcpOwner = await McpHostOwner.OpenStandardInputAsync(
                        (approval, token) => McpHistoryApprovalValidator.ValidateAsync(approval, store, token),
                        (id, token) => Task.FromResult(coordinator.GetJob(id, token)), store.Query,
                        (job, item, sequence, token) => ((IResultStore)store).GetItem(job, item, sequence, token), stopping.Token);
                }
                catch (Exception error) when (error is not OutOfMemoryException)
                {
                    // Ordinary search remains usable, but no approval authority exists.
                    try { Console.Error.WriteLine("桌面授权通道无法建立，AI 接入保持关闭。"); } catch { }
                }
            }
            if (mcpOwner is not null)
                _ = mcpOwner.Completion.ContinueWith(completed =>
                {
                    var error = (Exception?)completed.Exception ?? new IOException("AI 授权资源状态无法确认。");
                    Interlocked.CompareExchange(ref asynchronousPipelineFailure, error, null);
                    try { stopping.Cancel(); } catch (Exception cancellationError) { error.Data["ListenerCancellationFailure"] = cancellationError; }
                }, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            using var listenerStopping = new CancellationTokenSource();
            using var listenerCancellation = CancellationTokenSource.CreateLinkedTokenSource(stopping.Token, listenerStopping.Token);
            var listenerToken = listenerCancellation.Token;
            var exitTransaction = new ExitTransaction(coordinator, readerRequests, async () =>
            {
                if (!await linkedSources.CloseAsync().ConfigureAwait(false)) return false;
                await indexes.CloseAsync().ConfigureAwait(false);
                await (portableViewClose ??= Task.Run(portableViews.Dispose)).ConfigureAwait(false);
                var task = reader.BeginCloseReaderAfterDrained();
                readerClose = host.ReaderClose = task;
                return await task.ConfigureAwait(false);
            }, () =>
            {
                Volatile.Write(ref readerClosed, true);
                listenerStopping.Cancel();
            }, error =>
            {
                Interlocked.CompareExchange(ref asynchronousPipelineFailure, error, null);
                try { stopping.Cancel(); }
                catch (Exception cancellationError) { error.Data["ListenerCancellationFailure"] = cancellationError; }
            }, () => Task.WhenAll(mcpReads.CloseAndDrain(), mcpOwner is null ? Task.CompletedTask : mcpOwner.DisposeAsync().AsTask()));
            var indexExit = new BodyIndexExitGate(exitTransaction.Inspect, exitTransaction.CommitAsync, () => indexes.State);
            var indexSnapshotFiles = new BodyIndexSnapshotRpcSession(indexes, operation => indexExit.Start(operation));
            var clients = new HashSet<Task>();
            Exception? hostFailure = null;
            var listenerRetryDelay = 100;
            var listenerFailures = 0;
            LocalHostPipeInstances? pipeInstances = null;
            host.SafeToFinalize = false;
            try
            {
            pipeInstances = new LocalHostPipeInstances(LocalEndpoint.Name(directory));
            while (!listenerToken.IsCancellationRequested)
            {
                try { await slots.WaitAsync(listenerToken); }
                catch (OperationCanceledException) { break; }
                LocalHostPipeInstances.Lease? pipe = null;
                var slotOwned = true;
                Exception? listenerAttemptFailure = null;
                var retryListener = false;
                try
                {
                try { pipe = await pipeInstances.CreateAsync(listenerToken); }
                catch (OperationCanceledException) when (listenerToken.IsCancellationRequested) { break; }
                try { await pipe.Stream.WaitForConnectionAsync(listenerToken); }
                catch (OperationCanceledException) when (listenerToken.IsCancellationRequested) { break; }
                catch (IOException error) when (error.InnerException is null && !listenerToken.IsCancellationRequested)
                {
                    if (++listenerFailures >= 6) throw;
                    listenerAttemptFailure = error; retryListener = true;
                }
                if (!retryListener)
                {
                listenerRetryDelay = 100;
                listenerFailures = 0;
                var acceptedPipe = pipe ?? throw new InvalidOperationException("Listener was not created.");
                var registered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                Task? task = null, monitor = null;
                try
                {
                    task = Task.Run(async () =>
                    {
                        if (!await registered.Task.ConfigureAwait(false)) return;
                        Exception? rpcFailure = null, disposalFailure = null, releaseFailure = null;
                        try
                        {
                            try { if (await ReadAwareRpcSession.RunAsync(acceptedPipe.Stream, readSlots, stopping.Token, Dispatch, SafeMessage,
                                headerStopping: listenerToken,
                                mcpLease: mcpOwner is null ? null : mcpOwner.Gateway.DeliveryAsync,
                                authenticateMcp: mcpOwner is null ? null : mcpOwner.Gateway.AuthenticateAsync,
                                dispatchMcp: mcpOwner is null ? null : mcpOwner.Gateway.DispatchAsync,
                                mcpSpecial: mcpOwner is null ? null : mcpOwner.SpecialAsync,
                                archiveTransfer: async (request, output, token) =>
                                {
                                    using var admission = readerRequests.Enter();
                                    var transfer = request.Payload.Deserialize<ArchiveTransferRequest>(Protocol.Json)
                                        ?? throw new ArgumentException("文件交接信息无效。");
                                    return await coordinator.CopyArchiveMemberAsync(transfer, output, token).ConfigureAwait(false);
                                },
                                reportTransfer: async (request, output, token) =>
                                {
                                    using var admission = readerRequests.Enter();
                                    if (request.Command == "reportTermEvidence")
                                    {
                                        var terms = request.Payload.Deserialize<HitNavigationRequest>(Protocol.Json)
                                            ?? throw new ArgumentException("关键词报告信息无效。");
                                        return await coordinator.CopyHistoricalTermEvidenceAsync(terms, output, token).ConfigureAwait(false);
                                    }
                                    var report = request.Payload.Deserialize<ReportEvidenceRequest>(Protocol.Json)
                                        ?? throw new ArgumentException("报告信息无效。");
                                    return await coordinator.CopyHistoricalEvidenceAsync(report.Navigation, output, token, report.IncludeSource).ConfigureAwait(false);
                                },
                                portableTransfer: async (request, pipe, send, progress, token) =>
                                {
                                    using var admission = request.Command == "portableViewClose" ? null : readerRequests.Enter();
                                    return await portableFiles.RunAsync(request, pipe, send, progress, token).ConfigureAwait(false);
                                },
                                indexSnapshotTransfer: async (request, pipe, send, progress, token) =>
                                {
                                    using var admission = readerRequests.Enter();
                                    return await indexSnapshotFiles.RunAsync(request, pipe, send, progress, token).ConfigureAwait(false);
                                },
                                examplesTransfer: async (request, upload, output, token) =>
                                {
                                    using var admission = readerRequests.Enter();
                                    return await TransferRuleTextExamples(request, upload, output, token).ConfigureAwait(false);
                                })) stopping.Cancel(); }
                            catch (Exception error) { rpcFailure = error; }
                            try { await acceptedPipe.DisposeAsync().ConfigureAwait(false); }
                            catch (Exception error) { disposalFailure = error; }
                        }
                        finally
                        {
                            try { slots.Release(); }
                            catch (Exception error) { releaseFailure = error; }
                        }
                        if (rpcFailure is not null || disposalFailure is not null || releaseFailure is not null)
                            ThrowRetainedFailures(rpcFailure, disposalFailure, releaseFailure);
                    });
                    monitor = task.ContinueWith(completed =>
                    {
                        if (!completed.IsCompletedSuccessfully) stopping.Cancel();
                    }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
                    lock (clients)
                    {
                        clients.RemoveWhere(x => x.IsCompletedSuccessfully);
                        clients.Add(task);
                        clients.Add(monitor);
                    }
                    pipe = null;
                    slotOwned = false;
                    registered.SetResult(true);
                }
                catch (Exception registrationFailure)
                {
                    registered.TrySetResult(false);
                    Exception? taskFailure = null, monitorFailure = null;
                    try { if (task is not null) await task.ConfigureAwait(false); }
                    catch (Exception error) { taskFailure = error; }
                    try { if (monitor is not null) await monitor.ConfigureAwait(false); }
                    catch (Exception error) { monitorFailure = error; }
                    ThrowRetainedFailures(registrationFailure, taskFailure, monitorFailure);
                    throw;
                }
                }
                }
                catch (Exception error) { listenerAttemptFailure = error; throw; }
                finally
                {
                    if (slotOwned)
                    {
                        Exception? disposalFailure = null, releaseFailure = null;
                        try { if (pipe is not null) await pipe.DisposeAsync().ConfigureAwait(false); }
                        catch (Exception error) { disposalFailure = error; }
                        try { slots.Release(); }
                        catch (Exception error) { releaseFailure = error; }
                        if (disposalFailure is not null || releaseFailure is not null)
                            ThrowRetainedFailures(listenerAttemptFailure, disposalFailure, releaseFailure);
                    }
                }
                if (retryListener)
                {
                    try { await Task.Delay(listenerRetryDelay, listenerToken); }
                    catch (OperationCanceledException) when (listenerToken.IsCancellationRequested) { break; }
                    listenerRetryDelay = Math.Min(listenerRetryDelay * 2, 2000);
                }
            }
            }
            catch (Exception error) { hostFailure = error; }
            var pipelineFailure = Volatile.Read(ref asynchronousPipelineFailure);
            if (pipelineFailure is not null)
                hostFailure = hostFailure is null ? pipelineFailure : new AggregateException(hostFailure, pipelineFailure);
            if (listenerStopping.IsCancellationRequested)
            {
                try
                {
                    var operation = exitTransaction.ObservePipeline() ?? throw new IOException("后台退出状态无法确认。");
                    if (await operation.ConfigureAwait(false) != ExitState.Completed)
                        throw new IOException("后台清理尚未完成。", exitTransaction.LastFailure);
                }
                catch (Exception error) { hostFailure = hostFailure is null ? error : new AggregateException(hostFailure, error); }
            }
            if (hostFailure is not null)
            {
                hostFailure = ReportEmergencyFailure(hostFailure, hostFailure);
                try { stopping.Cancel(); }
                catch (Exception error) { hostFailure = new AggregateException(hostFailure, error); }
            }
            Task[] pending;
            lock (clients) pending = clients.ToArray();
            var pendingTasks = Task.WhenAll(pending);
            try { await pendingTasks; }
            catch (Exception error)
            {
                var clientFailure = (Exception?)pendingTasks.Exception ?? error;
                hostFailure = hostFailure is null ? clientFailure : new AggregateException(hostFailure, clientFailure);
            }
            if (hostFailure is not null)
            {
                hostFailure = ReportEmergencyFailure(hostFailure, hostFailure);
                try { stopping.Cancel(); }
                catch (Exception error) { hostFailure = new AggregateException(hostFailure, error); }
                var reported = false;
                while (true)
                {
                    if (readerClose is { IsFaulted: true } or { IsCanceled: true })
                    {
                        if (readerClose.Exception is { } error) hostFailure = ReportEmergencyFailure(hostFailure, error);
                        await Task.Delay(Timeout.InfiniteTimeSpan);
                    }
                    try
                    {
                        var status = await exitTransaction.EmergencyAsync();
                        if (status.State == ExitState.Completed) break;
                        if (status.State == ExitState.CommittedPending) continue;
                        var failure = exitTransaction.LastFailure ?? new IOException("后台清理状态无法确认。");
                        if (!reported) { hostFailure = ReportEmergencyFailure(hostFailure, failure); reported = true; }
                        if (!CanRetryEmergencyShutdown(failure)) await Task.Delay(Timeout.InfiniteTimeSpan);
                        await Task.Delay(TimeSpan.FromSeconds(2));
                        var retry = await exitTransaction.ContinueAsync(exitTransaction.InstanceId, status.Attempt, CancellationToken.None);
                        if (retry.State == ExitState.Completed) break;
                    }
                    catch (Exception error)
                    {
                        if (!reported)
                        {
                            hostFailure = ReportEmergencyFailure(hostFailure, error);
                            reported = true;
                        }
                        if (readerClose is { IsFaulted: true } or { IsCanceled: true })
                            await Task.Delay(Timeout.InfiniteTimeSpan);
                        if (CanRetryEmergencyShutdown(error)) await Task.Delay(TimeSpan.FromSeconds(2));
                        else await Task.Delay(Timeout.InfiniteTimeSpan);
                    }
                }
                try { if (pipeInstances is not null) await pipeInstances.EnsureClosedAsync(); }
                catch (Exception error) { throw ReportEmergencyFailure(hostFailure, error); }
                host.SafeToFinalize = true;
                ExceptionDispatchInfo.Capture(hostFailure).Throw();
            }
            if (!Volatile.Read(ref readerClosed)) throw new IOException("Reader shutdown was not confirmed.");
            try { if (pipeInstances is not null) await pipeInstances.EnsureClosedAsync(); }
            catch (Exception error) { throw ReportEmergencyFailure(error, error); }
            host.SafeToFinalize = true;
            return 0;

            StartReceipt CancelStartWithLinkedApproval(string commandId)
            {
                return LinkedStartCancellation.Cancel(commandId, coordinator.CancelStart, linkedSources.RevokePendingStart);
            }

            async Task<object> Dispatch(RpcRequest request, CancellationToken token)
            {
                using var admission = ReadAwareRpcSession.ReadsSource(request.Command) || BodyIndexProtocol.StartsOperation(request.Command) || ResultAnnotationProtocol.IsMutation(request.Command) || FilterConfigurationContract.IsCommand(request.Command) || ConverterConfigurationProtocol.IsCommand(request.Command) || PublicLocationFilterRpc.IsCatalogCommand(request.Command) || RulePackageRpc.IsCommand(request.Command) ? readerRequests.Enter() : null;
                if (RulePackageRpc.IsCommand(request.Command)) return await rulePackages.RunAsync(request, token).ConfigureAwait(false);
                if (ResultAnnotationProtocol.IsCommand(request.Command))
                    return ResultAnnotationRpc.Run(store, request, token);
                if (request.Command == "scanComparison")
                    return ScanComparisonRpc.Run(store, request, token);
                if (request.Command == "bodyIndexQuery")
                    return await indexQueries.ExecuteAsync(BodyIndexQueryContract.Read(request.Payload), token);
                if (BodyIndexProtocol.IsCommand(request.Command))
                    return BodyIndexProtocol.StartsOperation(request.Command)
                        ? await indexExit.Start(() => BodyIndexRpc.RunAsync(indexes, request, token))
                        : await BodyIndexRpc.RunAsync(indexes, request, token);
                return request.Command switch
            {
                "ping" => true,
                "filterConfigurationObserve" => reader.ObserveFilterConfiguration(FilterConfigurationContract.ReadExtension(request.Payload), token)!,
                "filterConfigurationState" or "filterConfigurationApply" => await FilterConfigurationRpc.RunAsync(reader, request, token),
                "converterConfigurationState" or "converterConfigurationApply" => await ConverterConfigurationRpc.RunAsync(reader, request, token),
                "fileListDiscover" or "fileListPrepare" or "fileListInspect" or "fileListRevise" => await ReferenceFileListRpc.RunAsync(wordLists, request, token),
                "documentParseCacheState" or "documentParseCacheApply" or "documentParseCachePersist" or "documentParseCacheClear" => await DocumentParseCacheRpc.RunAsync(reader, request, token),
                "encodeScanConditions" => SavedScanConditions.Encode(request.Payload.Deserialize<ScanRequest>(Protocol.Json)!),
                "decodeScanConditions" => SavedScanConditions.Decode(request.Payload.Deserialize<byte[]>(Protocol.Json)!),
                "decodeDesktopScanConditions" => DecodeDesktopScanConditions(request.Payload.Deserialize<byte[]>(Protocol.Json)!),
                "encodeDesktopScanConditions" => EncodeDesktopScanConditions(request.Payload),
                "resolveDesktopConditionLocations" => await ResolveDesktopConditionLocations(request.Payload, directory, token).ConfigureAwait(false),
                "previewDesktopLocationExpression" => await PreviewDesktopLocationExpression(request.Payload, directory, token).ConfigureAwait(false),
                "readDesktopConditionSources" => await ReadDesktopConditionSources(request.Payload, directory, token).ConfigureAwait(false),
                "readDesktopLocationList" or "prepareDesktopLocationListSave" or "saveDesktopLocationList" =>
                    await DesktopLocationList(request.Command, request.Payload, directory, token).ConfigureAwait(false),
                "preparePublicLocationFilters" => await PreparePublicLocationFilters(request.Payload, directory, token).ConfigureAwait(false),
                "publicLocationFiltersState" or "publicLocationFiltersSave" or "publicLocationFiltersInspect" or "publicLocationFiltersRestore" =>
                    PublicLocationFilterRpc.Run(directory, request, token),
                "mcpCapabilities" => McpCapabilitiesFor(request),
                "mcpStatus" => throw new McpAccessDeniedException(),
                // Legacy label-only MCP requests must never become authorized merely
                // because a future control session creates a registry entry.
                "mcpGuardedStatus" or "mcpSharedSearches" or "mcpResults" or "mcpDetails" or "mcpValidateRevision" or "mcpBeginDelivery" => throw new McpAccessDeniedException(),
                "start" => await Start(request.Payload.Deserialize<StartCommand>(Protocol.Json)!, token),
                "startReceipt" => LinkedStartCancellation.Observe(StartCommandId(request),
                    coordinator.GetStartReceipt(StartCommandId(request), token), linkedSources.RevokePendingStart),
                "cancelStart" => CancelStartWithLinkedApproval(StartCommandId(request)),
                "resultScopeSeed" => ResultScopeContract.Seed(request.Payload.Deserialize<ResultScopeDefinition>(Protocol.Json)!),
                "beginResultScope" => coordinator.BeginResultScope(request.Payload.Deserialize<BeginResultScopeCommand>(Protocol.Json)!, token),
                "appendResultScope" => coordinator.AppendResultScope(request.Payload.Deserialize<AppendResultScopeCommand>(Protocol.Json)!, token),
                "sealResultScope" => coordinator.SealResultScope(request.Payload.Deserialize<SealResultScopeCommand>(Protocol.Json)!, token),
                "wordList" => await WordListResolver.PreviewAsync(wordLists, request.Payload.Deserialize<WordListPreviewRequest>(Protocol.Json)!, token),
                "referenceWords" => await PreviewReferenceWords(request, token),
                "referenceNameWords" => await PreviewReferenceNameWords(request, token),
                "referenceWordsSmartQuotes" => await PreviewReferenceWords(request, token, true),
                "referenceNameSmartQuotes" => await PreviewReferenceNameWords(request, token, true),
                "fileHash" => await FileHashResolver.PreviewAsync(fileHasher, wordLists, request.Payload.Deserialize<FileHashCondition>(Protocol.Json)!, token),
                "status" => coordinator.GetJob(JobId(request), token),
                "history" => coordinator.QueryHistory(request.Payload.Deserialize<HistoryRequest>(Protocol.Json)!, token),
                "reportOrdinalWords" => ReportOrdinalWords.Classify(request.Payload.Deserialize<string[]>(Protocol.Json), token),
                "jobs" => coordinator.ListJobs().Select(job => new JobSummary(job.Id, job.Started, job.Status,
                    job.Request.ResultScope is { } scope ? ResultScopeContract.Describe(scope) :
                        string.Join("、", job.Request.Roots).Length > 240 ? string.Join("、", job.Request.Roots)[..240] + "…" : string.Join("、", job.Request.Roots), job.Processed, job.Matches, job.Issues, job.Undetermined)).ToArray(),
                "page" => coordinator.Query(request.Payload.Deserialize<PageRequest>(Protocol.Json)!, token),
                "pageAnnotationSources" => ResultAnnotationRpc.PageWithSources(
                    coordinator.Query(request.Payload.Deserialize<PageRequest>(Protocol.Json)!, token), token),
                "confirmResultAnnotation" => ResultAnnotationRpc.Confirm(store, request.Payload, token),
                "pagePreview" => coordinator.QueryFirstPagePreview(request.Payload.Deserialize<PageRequest>(Protocol.Json)!, token),
                "issueGroups" => coordinator.ReadIssueGroups(request.Payload.Deserialize<IssueGroupsRequest>(Protocol.Json)!, token),
                "complete-result" => await coordinator.CompleteResultAsync(request.Payload.Deserialize<CompleteResultRequest>(Protocol.Json)!, token),
                "preview" => await documentCache.PreviewAsync(request.Payload.Deserialize<PreviewRequest>(Protocol.Json)!, token),
                "findInFile" => await documentCache.FindInFileAsync(request.Payload.Deserialize<PreviewFindRequest>(Protocol.Json)!, token),
                "navigateHits" => await documentCache.NavigateHitsAsync(request.Payload.Deserialize<HitNavigationRequest>(Protocol.Json)!, token),
                "visualPreview" => await coordinator.VisualPreviewAsync(request.Payload.Deserialize<VisualPreviewRequest>(Protocol.Json)!, token),
                "explain" => await coordinator.ExplainAsync(request.Payload.Deserialize<ExplainRequest>(Protocol.Json)!, token),
                "pause" => coordinator.Pause(JobId(request)),
                "pauseVerified" => coordinator.PauseVerified(request.Payload.Deserialize<VerifiedJobCommand>(Protocol.Json) ?? throw new ArgumentException("任务身份无法确认。")),
                "resume" => coordinator.Resume(JobId(request)),
                "resumeRecoveryVerified" => coordinator.ResumeRecoveryVerified(request.Payload.Deserialize<VerifiedJobCommand>(Protocol.Json) ?? throw new ArgumentException("任务身份无法确认。")),
                "resumePaused" => coordinator.ResumePaused(JobId(request)),
                "resumePausedVerified" => coordinator.ResumePausedVerified(request.Payload.Deserialize<VerifiedJobCommand>(Protocol.Json) ?? throw new ArgumentException("任务身份无法确认。")),
                "stop" => await coordinator.StopAsync(JobId(request)),
                "stopVerified" => await coordinator.StopVerifiedAsync(request.Payload.Deserialize<VerifiedJobCommand>(Protocol.Json) ?? throw new ArgumentException("任务身份无法确认。")),
                "rules" => store.GetRules(),
                "ruleSnapshot" => coordinator.GetRuleSnapshot(),
                "getFileListRuleHash" => ReferenceFileListRpc.RuleHash(request.Payload),
                "previewRuleTextExport" => PreviewRuleTextExport(request.Payload.Deserialize<RuleTextExportRequest>(Protocol.Json)!, token),
                "previewRuleTextImport" => await PreviewRuleTextImport(request, token),
                "previewRuleTextMerge" => EnsureRuleTextPreviewFits(request.RequestId, RuleTextImport.Merge(
                    request.Payload.Deserialize<RuleTextMergeRequest>(Protocol.Json)!, token)),
                "openRuleTextEditor" => OpenRuleTextEditor(request.Payload.Deserialize<RuleTextEditorRequest>(Protocol.Json)!, token),
                "readLegacyWordListSettings" => LegacyWordListSettingsReader.ReadFile(
                    request.Payload.ValueKind == JsonValueKind.String && request.Payload.GetString() is { } path && Path.IsPathFullyQualified(path)
                        ? path : throw new ArgumentException("请选择一个本机设置文件。"), token),
                "previewRuleTextVisual" => PreviewRuleTextVisual(request.Payload.Deserialize<RuleTextVisualRequest>(Protocol.Json)!, token),
                "previewRuleTextEdit" => PreviewRuleTextEdit(request, token),
                "previewRuleTextSelection" => PreviewRuleTextSelection(request, token),
                "trialRuleTextRow" => await TrialRuleTextRow(request, token),
                "readRuleTextExamplePair" => await RuleTextExamplePair(request, read: true, token),
                "encodeRuleTextExamplePair" => await RuleTextExamplePair(request, read: false, token),
                "saveRules" or "saveRulesWithText" => SaveRules(request.Payload.Deserialize<RuleSaveCommand>(Protocol.Json)!),
                "inspectExit" => indexExit.Inspect(),
                "commitExit" => await indexExit.CommitAsync(ExitProtocol.ReadSnapshot(request.Payload), token),
                "observeExit" => exitTransaction.Observe(ExitProtocol.ReadInstance(request.Payload)),
                "continueExit" => await ContinueExit(ExitProtocol.ReadContinue(request.Payload), token),
                "quit" => throw new ArgumentException("软件组件版本不一致，请重新打开软件。"),
                _ => throw new ArgumentException("不支持的操作。")
                };
            }

            McpCapabilities McpCapabilitiesFor(RpcRequest request)
            {
                var command = request.Payload.Deserialize<McpCapabilitiesRequest>(Protocol.Json)
                    ?? throw new ArgumentException("AI 连接信息无效。");
                return new McpCapabilities(false, false, "disabled");
            }

            async Task<ReferenceWordListConversion> PreviewReferenceWords(RpcRequest request, CancellationToken token, bool normalizeQuotes = false)
            {
                var command = request.Payload.Deserialize<ReferenceWordListRequest>(Protocol.Json) ?? throw new ArgumentException("词表转换信息无效。");
                if (command.NormalizeQuotes != normalizeQuotes) throw new ArgumentException("词表转换选项与操作不一致。");
                var result = await ReferenceWordListConverter.PreviewAsync(wordLists, command.Reference, command.Wildcards, command.RequireAll, token,
                    normalizeQuotes, command.IncludeOriginalBytes, command.RegexOperands, command.LegacyLineLength, command.LegacyDefaultNearGap,
                    command.LegacyLikeProfile, command.CountMatchedRows);
                ReferenceWordListContract.Validate(result, command.Reference, command.LegacyLikeProfile, command.CountMatchedRows,
                    command.Wildcards && !command.RegexOperands, command.LegacyLineLength, true);
                var envelope = new RpcResponse(request.RequestId, true, JsonSerializer.SerializeToElement(result, Protocol.Json));
                if (JsonSerializer.SerializeToUtf8Bytes(envelope, Protocol.Json).Length > Protocol.MaxFrameBytes)
                    throw new ArgumentException("词表转换结果过大，请拆分词表。" );
                return result;
            }

            async Task<ReferenceNameWordListConversion> PreviewReferenceNameWords(RpcRequest request, CancellationToken token, bool normalizeQuotes = false)
            {
                var command = request.Payload.Deserialize<ReferenceWordListRequest>(Protocol.Json) ?? throw new ArgumentException("词表转换信息无效。");
                if (command.CountMatchedRows || command.RegexOperands || command.LegacyLineLength is not null || command.LegacyDefaultNearGap is not null || command.LegacyLikeProfile is not null)
                    throw new ArgumentException("旧版样式组合、长行和词距设置只适用于正文词表。");
                if (command.NormalizeQuotes != normalizeQuotes) throw new ArgumentException("词表转换选项与操作不一致。");
                var result = await ReferenceNameWordListConverter.PreviewAsync(wordLists, command.Reference, command.Wildcards, command.RequireAll, token,
                    normalizeQuotes, command.IncludeOriginalBytes);
                ReferenceNameWordListContract.Validate(result, command.Reference, command.Wildcards);
                var envelope = new RpcResponse(request.RequestId, true, JsonSerializer.SerializeToElement(result, Protocol.Json));
                if (JsonSerializer.SerializeToUtf8Bytes(envelope, Protocol.Json).Length > Protocol.MaxFrameBytes)
                    throw new ArgumentException("词表转换结果过大，请拆分词表。");
                return result;
            }

            Task<ExitStatus> ContinueExit(ContinueExitCommand command, CancellationToken token) =>
                exitTransaction.ContinueAsync(command.InstanceId, command.ExpectedAttempt, token);

            async Task<JobInfo> Start(StartCommand command, CancellationToken token)
            {
                ArgumentNullException.ThrowIfNull(command);
                if (JsonSerializer.SerializeToUtf8Bytes(command.Request, Protocol.Json).Length > 256 * 1024)
                    throw new ArgumentException("查找条件过多，请拆成较小的规则集。");
                return await coordinator.StartAsync(command.Request, command.CommandId, token);
            }
            RuleTextExportPart[] PreviewRuleTextExport(RuleTextExportRequest command, CancellationToken token)
            {
                ArgumentNullException.ThrowIfNull(command);
                token.ThrowIfCancellationRequested();
                return RuleTextSources.PreviewExport(ReadRuleForText(command.RuleId, command.ExpectedToken), token);
            }

            RuleSet ReadRuleForText(string id, string expectedToken)
            {
                RuleSaveContract.ValidateHash(expectedToken);
                if (string.IsNullOrWhiteSpace(id) || id.Length > 128) throw new ArgumentException("请先选择已保存的规则集。");
                var snapshot = coordinator.GetRuleSnapshot();
                if (snapshot.Token != expectedToken) throw new ArgumentException("规则集已变化，请重新选择后再试。");
                return snapshot.Rules.FirstOrDefault(value => value.Id == id)
                    ?? throw new ArgumentException("请先保存要操作的规则集。");
            }

            RuleTextSource ReadSourceForEditor(RuleTextEditorRequest command)
            {
                ArgumentNullException.ThrowIfNull(command);
                if (!Enum.IsDefined(command.Kind)) throw new ArgumentException("请选择名称或正文词表。");
                var rule = ReadRuleForText(command.RuleId, command.ExpectedToken);
                return (command.Kind == WordListKind.Name ? rule.NameTextSource : rule.BodyTextSource)
                    ?? throw new ArgumentException("当前条件缺少可编辑的词表原文。");
            }

            RuleTextEditorDocument OpenRuleTextEditor(RuleTextEditorRequest command, CancellationToken token) =>
                RuleTextImport.OpenEditor(command.Kind, ReadSourceForEditor(command), token);

            RuleTextVisualPreview PreviewRuleTextVisual(RuleTextVisualRequest command, CancellationToken token)
            {
                ArgumentNullException.ThrowIfNull(command);
                if (command.Document is null) throw new ArgumentException("请选择要编辑的词表条目。");
                if ((command.Condition is null) == (command.Expression is null)) throw new ArgumentException("请选择一条条件进行编辑。");
                var source = RuleTextImport.ApplyLegacyLikeOption(command.Document.Kind, ReadSourceForEditor(command.Document),
                    command.ChangeLegacyLikeProfile, command.LegacyLikeProfile);
                source = RuleTextImport.ApplyLegacyNearOption(command.Document.Kind, source,
                    command.ChangeLegacyDefaultNearGap, command.LegacyDefaultNearGap);
                if (command.NormalizeQuotes is { } quotes) source = source with { NormalizeQuotes = quotes };
                source = RuleTextImport.ApplyLegacyLineLengthOption(command.Document.Kind, source, command.ChangeLegacyLineLength, command.LegacyLineLength);
                token.ThrowIfCancellationRequested();
                return command.Condition is { } condition
                    ? new(null, RuleTextVisual.Write(command.Document.Kind, source, condition))
                    : new(RuleTextVisual.Read(command.Document.Kind, source, command.Expression!), null);
            }

            RuleTextImportPreview PreviewRuleTextEdit(RpcRequest request, CancellationToken token)
            {
                var command = request.Payload.Deserialize<RuleTextEditRequest>(Protocol.Json)
                    ?? throw new ArgumentException("词表编辑信息无效。");
                var source = ReadSourceForEditor(command.Document);
                var preview = RuleTextImport.PreviewEdit(source, command, token);
                return EnsureRuleTextPreviewFits(request.RequestId, preview);
            }

            RuleTextImportPreview PreviewRuleTextSelection(RpcRequest request, CancellationToken token)
            {
                var command = request.Payload.Deserialize<RuleTextSelectionRequest>(Protocol.Json);
                if (command is null || command.Edit is not { } edit) throw new ArgumentException("词表勾选信息无效。");
                var source = ReadSourceForEditor(edit.Document);
                var preview = RuleTextImport.PreviewSelection(edit.Document.Kind, source, edit, command.Lines, token);
                return EnsureRuleTextPreviewFits(request.RequestId, preview, "勾选内容过多，请分批导出。");
            }

            async Task<RuleTextRowTrialResult> TrialRuleTextRow(RpcRequest request, CancellationToken token)
            {
                var command = request.Payload.Deserialize<RuleTextRowTrialRequest>(Protocol.Json);
                if (command is null || command.Document is null) throw new ArgumentException("请选择要试用的词表条目。");
                var rule = ReadRuleForText(command.Document.RuleId, command.Document.ExpectedToken);
                return await RuleTextRowTrial.EvaluateAsync(rule, command, token);
            }

            async Task<object> RuleTextExamplePair(RpcRequest request, bool read, CancellationToken token)
            {
                var command = request.Payload.Deserialize<RuleTextExamplePairRequest>(Protocol.Json);
                var context = command?.Context;
                var (rule, document, key) = RuleTextExampleIdentity(context);
                token.ThrowIfCancellationRequested();
                if (!read)
                {
                    if (context!.Samples is not [var positive, var negative])
                        throw new ArgumentException("请选择一对正反例。");
                    var set = new RuleTextExampleSet(context.Expression, document.Kind, key,
                        [new("应匹配", positive, true), new("不应匹配", negative, false)]) { TextLineEndings = context.TextLineEndings };
                    return new { bytes = RuleTextExampleFile.Encode(set) };
                }
                var examples = await RuleTextExampleFile.ReadAsync(command!.Path ?? throw new ArgumentException("请选择一个正反例文件。"),
                    token).ConfigureAwait(false);
                _ = ReadRuleForText(document.RuleId, document.ExpectedToken);
                RuleTextExampleFile.RequireSameInterpretation(examples, context!.Expression, document.Kind, key, context.TextLineEndings);
                if (examples.Examples is not [var expected, var unexpected] || !expected.ExpectedMatch || unexpected.ExpectedMatch)
                    throw new ArgumentException("当前面板只接收按应匹配、不应匹配排列的一对样本，未截取或丢弃集合内容。");
                var samples = new[] { expected.Sample, unexpected.Sample };
                RequireExampleSources(samples, rule, document.Kind);
                return new { samples };
            }

            (RuleSet Rule, RuleTextEditorRequest Document, string Key) RuleTextExampleIdentity(RuleTextRowTrialRequest? context)
            {
                if (context?.Document is not { } document ||
                    !Enum.IsDefined(document.Kind) || !Enum.IsDefined(context.TextLineEndings) ||
                    document.Kind == WordListKind.Name && context.TextLineEndings != TextLineEndingMode.All)
                    throw new ArgumentException("请选择有效的词表条目。");
                var rule = ReadRuleForText(document.RuleId, document.ExpectedToken);
                var name = document.Kind == WordListKind.Name;
                if ((name ? rule.NameTextSource : rule.BodyTextSource) is null)
                    throw new ArgumentException("当前条件缺少可试用的词表原文。");
                var key = RuleTextExampleFile.InterpretationKey(rule, context.ChangeLegacyLikeProfile, context.LegacyLikeProfile,
                    context.TextLineEndings, context.ChangeLegacyDefaultNearGap, context.LegacyDefaultNearGap,
                    context.NormalizeQuotes, context.ChangeLegacyLineLength, context.LegacyLineLength);
                return (rule, document, key);
            }

            static void RequireExampleSources(IEnumerable<RuleTextRowSample> samples, RuleSet rule, WordListKind kind)
            {
                var name = kind == WordListKind.Name;
                if (samples.Any(sample => (name || !rule.Condition.IncludeFileName) && sample.FileName.Length != 0 ||
                    (name || !rule.Condition.IncludeFolderPath) && sample.Folder.Length != 0))
                    throw new ArgumentException("样本包含当前未启用的文件名或所在文件夹，未导入。");
            }

            async Task<ArchiveTransferReceipt> TransferRuleTextExamples(RpcRequest request, byte[] upload, Stream output, CancellationToken token)
            {
                var command = request.Payload.Deserialize<RuleTextExamplesRequest>(Protocol.Json)
                    ?? throw new ArgumentException("请选择有效的词表条目。");
                var context = command.Context;
                var (rule, document, key) = RuleTextExampleIdentity(context);
                byte[] bytes;
                if (command.Operation == "read" && upload.Length == 0 && command.Path is { } path)
                {
                    bytes = await RuleTextExampleFile.ReadBytesAsync(path, token).ConfigureAwait(false);
                    var examples = RuleTextExampleFile.Decode(bytes);
                    RuleTextExampleFile.RequireSameInterpretation(examples, context.Expression, document.Kind, key, context.TextLineEndings);
                    RequireExampleSources(examples.Examples.Select(item => item.Sample), rule, document.Kind);
                }
                else if (command.Operation is "save" or "evaluate" && upload.Length > 0 && command.Path is null)
                {
                    var items = JsonSerializer.Deserialize<RuleTextExample[]>(upload, Protocol.Json)
                        ?? throw new ArgumentException("正反例集合为空。");
                    var examples = RuleTextExampleFile.Copy(new(context.Expression, document.Kind, key, items)
                        { TextLineEndings = context.TextLineEndings });
                    RequireExampleSources(examples.Examples.Select(item => item.Sample), rule, document.Kind);
                    if (command.Operation == "save") bytes = RuleTextExampleFile.Encode(examples);
                    else
                    {
                        var report = await RuleTextExampleEvaluation.RunAsync(examples, context.Expression, document.Kind, key,
                            (expression, samples, batchToken) => RuleTextRowTrial.EvaluateAsync(rule,
                                context with { Expression = expression, Samples = samples }, batchToken), token).ConfigureAwait(false);
                        bytes = JsonSerializer.SerializeToUtf8Bytes(report, Protocol.Json);
                    }
                }
                else throw new ArgumentException("样例集合操作无效。");
                _ = ReadRuleForText(document.RuleId, document.ExpectedToken);
                token.ThrowIfCancellationRequested();
                await output.WriteAsync(bytes, token).ConfigureAwait(false);
                return new(bytes.Length, Convert.ToHexString(SHA256.HashData(bytes)));
            }

            async Task<RuleTextImportPreview> PreviewRuleTextImport(RpcRequest request, CancellationToken token)
            {
                var command = request.Payload.Deserialize<RuleTextImportRequest>(Protocol.Json)
                    ?? throw new ArgumentException("词表导入信息无效。");
                return EnsureRuleTextPreviewFits(request.RequestId, await RuleTextImport.PreviewAsync(wordLists, command, token));
            }

            RuleTextImportPreview EnsureRuleTextPreviewFits(string id, RuleTextImportPreview preview,
                string sizeError = "词表转换结果过大，请拆分后再导入。")
            {
                bool Fits()
                {
                    var envelope = new RpcResponse(id, true, JsonSerializer.SerializeToElement(preview, Protocol.Json));
                    return JsonSerializer.SerializeToUtf8Bytes(envelope, Protocol.Json).Length <= Protocol.MaxFrameBytes;
                }
                if (Fits()) return preview;
                // Optional display hints must never reduce the supported input size.
                if (preview.LineMeanings is not null)
                {
                    preview = preview with { LineMeanings = null };
                    if (Fits()) return preview;
                }
                // The preview may contain 4096 rejected rows. Keep each physical location and
                // cause, dropping only optional edits and using concise text for known causes.
                if (preview.DiagnosticSha256 is null) throw new ArgumentException(sizeError);
                preview = preview with
                {
                    Issues = preview.Issues.Select(i => i with
                    {
                        Suggestions = null,
                        Reason = i.Code switch
                        {
                            RuleTextDiagnosticCode.Quotes => "请确认是否连引号一起查找。",
                            RuleTextDiagnosticCode.MissingClose => "请核对右括号的位置。",
                            RuleTextDiagnosticCode.NeedGap => "请填写原来的词距。",
                            RuleTextDiagnosticCode.NeedProfile => "请选择原来的相似方式。",
                            _ => i.Reason
                        }
                    }).ToArray()
                };
                if (!Fits()) throw new ArgumentException(sizeError);
                return preview;
            }

            RuleSaveResponse SaveRules(RuleSaveCommand command)
            {
                ArgumentNullException.ThrowIfNull(command);
                RuleSaveContract.ValidateHash(command.ExpectedToken);
                var rules = command.Rules;
                ArgumentNullException.ThrowIfNull(rules);
                if (rules.Length > 1000 || rules.Any(x => x is null || string.IsNullOrWhiteSpace(x.Name) || x.Name.Length > 100))
                    throw new ArgumentException("规则名称不能为空或过长。");
                RuleSaveContract.ValidateSize(rules);
                var templates = rules.Select(rule => RuleTemplates.CopyRule(rule, template: true)).ToArray();
                foreach (var rule in templates) RuleTemplates.ValidateRule(rule);
                return coordinator.SaveRulesIfUnchanged(command.ExpectedToken, templates, command.SupportsTextSources, command.SupportsLegacyRowCounting,
                    command.SupportsFileListSources, command.SupportsLegacyPerLine);
            }

        }
        finally
        {
            if (!host.SafeToFinalize)
            {
                try { Console.Error.WriteLine("后台资源状态未确认，继续保留数据锁。"); } catch { }
                await Task.Delay(Timeout.InfiniteTimeSpan);
                GC.KeepAlive(host);
            }
            try { await host.FinalizeOnceAsync(); }
            catch (Exception error)
            {
                try { Console.Error.WriteLine(error); } catch { }
                await Task.Delay(Timeout.InfiniteTimeSpan);
                GC.KeepAlive(host);
            }
        }

        static string JobId(RpcRequest request) => request.Payload.Deserialize<JobCommand>(Protocol.Json)?.JobId ?? throw new ArgumentException("未选择任务。");
        static void ThrowRetainedFailures(Exception? first, Exception? second, Exception? third)
        {
            if (first is not null && second is null && third is null) ExceptionDispatchInfo.Capture(first).Throw();
            if (first is null && second is not null && third is null) ExceptionDispatchInfo.Capture(second).Throw();
            if (first is null && second is null && third is not null) ExceptionDispatchInfo.Capture(third).Throw();
            var failures = new List<Exception>(3);
            if (first is not null) failures.Add(first);
            if (second is not null) failures.Add(second);
            if (third is not null) failures.Add(third);
            if (failures.Count > 1) throw new AggregateException(failures);
        }
        static Exception ReportEmergencyFailure(Exception original, Exception error)
        {
            var retained = ReferenceEquals(original, error) ? original : new AggregateException(original, error);
            try { Console.Error.WriteLine(error); return retained; }
            catch (Exception reportingFailure) { return new AggregateException(retained, reportingFailure); }
        }
        static bool CanRetryEmergencyShutdown(Exception error)
        {
            if (error.Data.Count != 0 || error.InnerException?.Data.Count > 0) return false;
            return error switch
            {
                ExitCleanupPendingException pending => pending.InnerException is TimeoutException { InnerException: null },
                ExitCleanupInProgressException => true,
                ReaderShutdownPendingException { InnerException: null } => true,
                ReaderShutdownPendingException { InnerException: TimeoutException { InnerException: null } } => true,
                TimeoutException { InnerException: null } => true,
                TimeoutException { InnerException: OperationCanceledException { InnerException: null } } => true,
                IOException { InnerException: null } => true,
                _ => false
            };
        }
        static string StartCommandId(RpcRequest request) => request.Payload.Deserialize<StartCommandKey>(Protocol.Json)?.CommandId
            ?? throw new ArgumentException("无法确认本次扫描，请重试。");
        static string SafeMessage(Exception error) => error switch
        {
            StartCommandCanceledException => error.Message,
            ResultAnnotationConflictException => error.Message,
            JobStateException => error.Message,
            ScanCapabilityException => error.Message,
            ArgumentException => error.Message.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)[0],
            ScanExecutionException => error.Message,
            ReaderRequestDrainingException or ReaderShutdownPendingException => error.Message,
            ReadRequestBusyException or RecheckBusyException or InvalidExclusionPathException => error.Message,
            LegacySnapshotCleanupException or DesktopConditionLocationException or RulePackageOperationException => error.Message,
            PersistentLocationFiltersFile.CatalogReadException => error.Message,
            InvalidDataException or FileNotFoundException or DirectoryNotFoundException => error.Message,
            UnauthorizedAccessException => "无法访问该位置，请检查文件权限。",
            NotSupportedException => "暂不支持此操作。",
            OperationCanceledException => "操作已取消或等待超时。",
            IOException => "文件或数据暂时无法读写。已保存的结果会保留，请检查磁盘后重试。",
            _ => "操作未完成，请重新打开软件后重试。"
        };
    }
}
