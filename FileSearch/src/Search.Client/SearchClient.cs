using System.IO.Pipes;
using System.Text.Json;
using Search.Contracts;

namespace Search.Client;

public sealed partial class SearchClient
{
    private sealed class ReadResponseTimeoutException(string message) : TimeoutException(message);
    private readonly string dataDirectory;
    private readonly TimeSpan responseIdleTimeout;
    private readonly PreviewReadDrain previewReads = new();
    private Func<NamedPipeClientStream, bool>? peerVerifier;

    public SearchClient(string dataDirectory) : this(dataDirectory, TimeSpan.FromSeconds(65)) { }
    internal SearchClient(string dataDirectory, TimeSpan responseIdleTimeout)
    {
        if (responseIdleTimeout <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(responseIdleTimeout));
        this.dataDirectory = dataDirectory;
        this.responseIdleTimeout = responseIdleTimeout;
    }

    // Desktop installs this once before making normal requests. Other clients keep
    // their existing protocol; this check binds a connection, not an application identity.
    internal void SetPeerVerifier(Func<NamedPipeClientStream, bool> verifier)
    {
        ArgumentNullException.ThrowIfNull(verifier);
        if (Interlocked.CompareExchange(ref peerVerifier, verifier, null) is not null)
            throw new InvalidOperationException("扫描组件校验已设置。");
    }

    public async Task<T> CallAsync<T>(string command, object payload, CancellationToken cancellationToken = default, int connectTimeoutMilliseconds = 3000)
    {
        using var previewAdmission = command is "preview" or "findInFile" or "visualPreview" ? previewReads.Enter() : null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(responseIdleTimeout);
        await using var pipe = new NamedPipeClientStream(".", LocalEndpoint.Name(dataDirectory), PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        if (connectTimeoutMilliseconds is < 1 or > 5000) throw new ArgumentOutOfRangeException(nameof(connectTimeoutMilliseconds));
        var id = Guid.NewGuid().ToString("N");
        var request = new RpcRequest(command, id, JsonSerializer.SerializeToElement(payload, Protocol.Json));
        try
        {
            await pipe.ConnectAsync(connectTimeoutMilliseconds, deadline.Token);
            if (peerVerifier is { } verify && !verify(pipe)) throw new PeerChangedException();
            if (command is "preview" or "findInFile" or "visualPreview")
            {
                cancellationToken.ThrowIfCancellationRequested();
                // Once writing begins, finish the frame before signalling cancellation.
                using var sendDeadline = new CancellationTokenSource(responseIdleTimeout);
                try { await Frames.WriteAsync(pipe, request, sendDeadline.Token).ConfigureAwait(false); }
                catch (Exception error) when (error is OperationCanceledException or ObjectDisposedException or IOException)
                {
                    throw new SearchServiceException("读取请求状态无法确认，请重新打开。", "ReadCleanupFailed");
                }
                return await ReadCancellablePreviewAsync<T>(pipe, id, cancellationToken);
            }
            await Frames.WriteAsync(pipe, request, deadline.Token);
            while (true)
            {
                var response = await Frames.ReadAsync<RpcResponse>(pipe, deadline.Token);
                if (response.RequestId != id) throw new InvalidDataException("响应与当前操作不一致。");
                if (response.WaitingForReadBudget || response.ReadingProgress)
                {
                    if (response.WaitingForReadBudget && response.ReadingProgress ||
                        response.ReadingProgress && command is not ("bodyIndexQuery" or "bodyIndexRenewalReceipt" or "bodyIndexSnapshotImportReceipt" or "bodyIndexBuildReceipt" or "bodyIndexDefinition" or "start" or "fileListPrepare" or "wordList" or "referenceWords" or "referenceNameWords" or "referenceWordsSmartQuotes" or "referenceNameSmartQuotes" or "previewRuleTextImport" or "fileHash" or "visualPreview" or
                        "complete-result" or "preview" or "findInFile" or "navigateHits" or "explain") ||
                        response.WaitingForReadBudget && command is not ("bodyIndexQuery" or "bodyIndexRenewalReceipt" or "bodyIndexSnapshotImportReceipt" or "bodyIndexBuildReceipt" or "bodyIndexDefinition" or "start" or "beginResultScope" or "appendResultScope" or "sealResultScope" or
                        "fileListPrepare" or "wordList" or "referenceWords" or "referenceNameWords" or "referenceWordsSmartQuotes" or "referenceNameSmartQuotes" or "previewRuleTextImport" or "fileHash" or "preview" or "findInFile" or "navigateHits" or "visualPreview" or "explain" or "complete-result") ||
                        !response.Ok || response.ErrorCode is not null || response.Error is not null || response.Payload.ValueKind != JsonValueKind.Null)
                        throw new InvalidDataException("等待信息与当前操作不一致。");
                    deadline.CancelAfter(responseIdleTimeout);
                    continue;
                }
                if (!response.Ok && response.ErrorCode == "ReadTimeout")
                {
                    if (command is not ("bodyIndexQuery" or "bodyIndexRenewalReceipt" or "bodyIndexSnapshotImportReceipt" or "bodyIndexBuildReceipt" or "bodyIndexDefinition" or "start" or "beginResultScope" or "appendResultScope" or "sealResultScope" or
                        "fileListPrepare" or "wordList" or "referenceWords" or "referenceNameWords" or "referenceWordsSmartQuotes" or "referenceNameSmartQuotes" or "previewRuleTextImport" or "fileHash" or "preview" or "findInFile" or "navigateHits" or "visualPreview" or "explain" or "complete-result") ||
                        response.Payload.ValueKind != JsonValueKind.False || string.IsNullOrWhiteSpace(response.Error))
                        throw new InvalidDataException("超时信息与当前操作不一致。");
                    throw new ReadResponseTimeoutException(response.Error);
                }
                if (!response.Ok) throw new SearchServiceException(response.Error ?? "操作未完成。", response.ErrorCode);
                try { return response.Payload.Deserialize<T>(Protocol.Json) ?? throw new InvalidDataException("响应为空。"); }
                catch (InvalidOperationException error) { throw new InvalidDataException("返回的内容无法读取，请重试。", error); }
            }
        }
        catch (SearchServiceException error) when (previewAdmission is not null && error.Code == "ReadCleanupFailed")
        { previewReads.MarkCleanupUnconfirmed(); throw; }
        catch (OperationCanceledException error) when (cancellationToken.IsCancellationRequested && error.CancellationToken == deadline.Token)
        { throw new OperationCanceledException(error.Message, error, cancellationToken); }
        catch (OperationCanceledException error) when (!cancellationToken.IsCancellationRequested)
        { throw new TimeoutException("等待超时，请稍后重试。", error); }
        catch (InvalidDataException) { throw; }
        catch (JsonException error) { throw new InvalidDataException("返回的内容无法读取，请重试。", error); }
        catch (PeerChangedException error)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (deadline.IsCancellationRequested) throw new TimeoutException("等待超时，请稍后重试。", error);
            throw;
        }
        catch (IOException error)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new IOException("连接已中断，请重试。", error);
        }
        catch (ReadResponseTimeoutException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw;
        }
        catch (TimeoutException error)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new TimeoutException("等待超时，请稍后重试。", error);
        }
    }

    internal Task<bool> PausePreviewReads() => previewReads.Pause();
    internal void ResumePreviewReads(bool warningReported) => previewReads.Resume(warningReported);

    // The Host monitors this duplex connection for a cancellation byte. Keep
    // receiving until its final response so resource cleanup is not mistaken for completion.
    private async Task<T> ReadCancellablePreviewAsync<T>(NamedPipeClientStream pipe, string id, CancellationToken cancellationToken)
    {
        using var timeout = new CancellationTokenSource(responseIdleTimeout);
        var cancellation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancellationRegistration = cancellationToken.Register(static state =>
            ((TaskCompletionSource)state!).TrySetResult(), cancellation);
        var signalled = false;
        var finalReceived = false;
        try
        {
            while (true)
            {
                var pending = Frames.ReadAsync<RpcResponse>(pipe, timeout.Token);
                if (!signalled && cancellationToken.CanBeCanceled &&
                    await Task.WhenAny(pending, cancellation.Task).ConfigureAwait(false) == cancellation.Task && !pending.IsCompleted)
                {
                    signalled = true;
                    try
                    {
                        await pipe.WriteAsync(new byte[] { 0 }, timeout.Token).ConfigureAwait(false);
                        await pipe.FlushAsync(timeout.Token).ConfigureAwait(false);
                        timeout.CancelAfter(responseIdleTimeout);
                    }
                    catch (Exception error) when (error is IOException or ObjectDisposedException or OperationCanceledException)
                    {
                        if (!pending.IsCompleted)
                        {
                            _ = pending.ContinueWith(static task => _ = task.Exception, CancellationToken.None,
                                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                            throw new SearchServiceException("取消后的读取状态无法确认，请重新打开。", "ReadCleanupFailed");
                        }
                    }
                }
                var response = await pending.ConfigureAwait(false);
                if (response.RequestId != id) throw new InvalidDataException("响应与当前操作不一致。");
                if (response.WaitingForReadBudget || response.ReadingProgress)
                {
                    if (response.WaitingForReadBudget && response.ReadingProgress || !response.Ok ||
                        response.ErrorCode is not null || response.Error is not null || response.Payload.ValueKind != JsonValueKind.Null)
                        throw new InvalidDataException("等待信息与当前操作不一致。");
                    if (!signalled) timeout.CancelAfter(responseIdleTimeout);
                    continue;
                }
                if (!response.Ok && (response.Payload.ValueKind != JsonValueKind.False ||
                    string.IsNullOrWhiteSpace(response.ErrorCode) || string.IsNullOrWhiteSpace(response.Error)) ||
                    response.Ok && (response.ErrorCode is not null || response.Error is not null))
                    throw new InvalidDataException("返回的内容无法读取，请重试。");
                finalReceived = true;
                if (!response.Ok && response.ErrorCode == "ReadCleanupFailed")
                    throw new SearchServiceException(response.Error ?? "读取资源未能安全结束，请检查后重新打开。", response.ErrorCode);
                cancellationToken.ThrowIfCancellationRequested();
                if (!response.Ok && response.ErrorCode == "ReadTimeout")
                {
                    if (response.Payload.ValueKind != JsonValueKind.False || string.IsNullOrWhiteSpace(response.Error))
                        throw new InvalidDataException("超时信息与当前操作不一致。");
                    throw new ReadResponseTimeoutException(response.Error);
                }
                if (!response.Ok) throw new SearchServiceException(response.Error ?? "操作未完成。", response.ErrorCode);
                try { return response.Payload.Deserialize<T>(Protocol.Json) ?? throw new InvalidDataException("响应为空。"); }
                catch (InvalidOperationException error) { throw new InvalidDataException("返回的内容无法读取，请重试。", error); }
            }
        }
        catch (Exception error) when ((signalled || cancellationToken.IsCancellationRequested) && !finalReceived &&
            error is (IOException or InvalidDataException or OperationCanceledException or ObjectDisposedException or JsonException))
        {
            throw new SearchServiceException("取消后的读取状态无法确认，请重新打开。", "ReadCleanupFailed");
        }
        catch (OperationCanceledException error) when (!cancellationToken.IsCancellationRequested)
        { throw new TimeoutException("等待超时，请稍后重试。", error); }
    }

    private sealed class PeerChangedException() : IOException("扫描组件已变化，请退出软件后重新打开。");

    public Task<JobInfo> StartAsync(ScanRequest request, string commandId, CancellationToken token = default)
    {
        ScanPathTextContract.ValidateRequest(request);
        LinkedScanSelectionContract.RequireAvailable(request);
        FilterReaderSelectionContract.RequireAvailable(request);
        ConverterReaderSelectionContract.RequireAvailable(request);
        request = request with
        {
            FilterReaders = FilterReaderSelectionContract.Copy(request.FilterReaders),
            LinkedScan = request.LinkedScan is null ? null : LinkedScanSelectionContract.Copy(request.LinkedScan),
            ConverterReaders = ConverterReaderSelectionContract.Copy(request.ConverterReaders)
        };
        if (request.SelectedRules is { } selected &&
            selected.Any(rule => rule is { NameTextSource: not null } or { BodyTextSource: not null }))
            request = request with { SelectedRules = selected.Select(rule => rule?.ForExecution()!).ToArray() };
        return CallAsync<JobInfo>("start", new StartCommand(request, commandId), token);
    }
    public Task<StartReceipt> GetStartReceiptAsync(string commandId, CancellationToken token = default) =>
        ReadStartReceiptAsync("startReceipt", commandId, token);
    public Task<StartReceipt> CancelStartAsync(string commandId, CancellationToken token = default) =>
        ReadStartReceiptAsync("cancelStart", commandId, token);
    private async Task<StartReceipt> ReadStartReceiptAsync(string command, string commandId, CancellationToken token)
    {
        StartControlContract.ValidateKey(commandId);
        var receipt = await CallAsync<StartReceipt>(command, new StartCommandKey(commandId), token).ConfigureAwait(false);
        try
        {
            var valid = StartControlContract.Validate(receipt, commandId);
            if (command == "cancelStart" && valid.State is StartReceiptState.Unknown or StartReceiptState.Preparing)
                throw new InvalidDataException("本次准备的取消结果无法确认，请重试。");
            return valid;
        }
        catch (ArgumentException error) { throw new InvalidDataException("返回的准备状态无法确认，请重试。", error); }
    }
    public Task<JobInfo> GetJobAsync(string id, CancellationToken token = default) => CallAsync<JobInfo>("status", new JobCommand(id), token);
    public Task<ExplainResponse> ExplainAsync(ExplainRequest request, CancellationToken token = default) => CallAsync<ExplainResponse>("explain", request, token);
    public Task<JobSummary[]> JobsAsync(CancellationToken token = default) => CallAsync<JobSummary[]>("jobs", new { }, token);
    public Task<HistoryPage> HistoryAsync(HistoryRequest request, CancellationToken token = default) => CallAsync<HistoryPage>("history", request, token);
    public Task<ResultPage> QueryAsync(PageRequest request, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        IssueGroupFilter.Validate(request.IssueGroup, request.View);
        request = request with { Range = ResultFilterRange.Normalize(request.Range), TextFilters = ResultTextFilters.Copy(request.TextFilters),
            AnnotationFilter = ResultAnnotationFilters.Copy(request.AnnotationFilter) };
        if (new[] { request.Filter, request.Extension }.Concat(request.Extensions ?? []).Concat(request.RuleIds ?? [])
            .Any(value => value is not null && !PreviewLayoutContract.WellFormed(value)))
            throw new ArgumentException("筛选文字无法识别，请重新输入。");
        foreach (var folder in request.Folders ?? [])
            if (folder is not null) ScanPathTextContract.Validate(folder);
        return ReadPageAsync();

        async Task<ResultPage> ReadPageAsync()
        {
            var page = await CallAsync<ResultPage>("page", request, token).ConfigureAwait(false);
            if (!ResultAnnotationFilters.ResponseMatches(request.AnnotationFilter, page.AnnotationBoundary) || page.Items is null || page.Boundary < 0 || page.Total < 0 || page.FoundTotal < 0 || page.UndeterminedTotal < 0 ||
                page.Items.Length > Math.Min(request.PageSize, 100) || page.Items.Length > page.Total ||
                page.Items.Length == 0 && page.NextCursor is not null ||
                request.Boundary is { } boundary && page.Boundary != boundary ||
                page.Items.Any(item => item is null || item.JobId != request.JobId || string.IsNullOrEmpty(item.Id) || string.IsNullOrEmpty(item.Path) ||
                    item.Sequence <= 0 || item.Sequence > page.Boundary || !ContentReadFailureContract.IsValid(item) ||
                    item.RuleResults is null || item.RuleResults.Any(rule => rule is null || rule.RuleId is null)))
                throw new InvalidDataException("返回的结果无法确认，请重试。");
            return page;
        }
    }
    public async Task<IssueGroupsResult> ReadIssueGroupsAsync(IssueGroupsRequest request, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        request.Validate();
        var result = await CallAsync<IssueGroupsResult>("issueGroups", request, token).ConfigureAwait(false);
        try { result.Validate(request); }
        catch (ArgumentException error) { throw new InvalidDataException("问题结果统计无法确认，请重新读取。", error); }
        return result;
    }

    public async Task<ResultPagePreview?> QueryFirstPagePreviewAsync(PageRequest request, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        IssueGroupFilter.Validate(request.IssueGroup, request.View);
        request = request with { Range = ResultFilterRange.Normalize(request.Range), TextFilters = ResultTextFilters.Copy(request.TextFilters),
            AnnotationFilter = ResultAnnotationFilters.Copy(request.AnnotationFilter) };
        if (request.Cursor is not null || request.PageSize is < 1 or > 100 || request.Boundary < 0)
            throw new ArgumentException("首批结果的范围无效。", nameof(request));
        if (new[] { request.Filter, request.Extension }.Concat(request.Extensions ?? []).Concat(request.RuleIds ?? [])
            .Any(value => value is not null && !PreviewLayoutContract.WellFormed(value)))
            throw new ArgumentException("筛选文字无法识别，请重新输入。");
        foreach (var folder in request.Folders ?? [])
            if (folder is not null) ScanPathTextContract.Validate(folder);
        ResultPagePreview page;
        try { page = await CallAsync<ResultPagePreview>("pagePreview", request, token).ConfigureAwait(false); }
        catch (SearchServiceException error) when (error.Code == "InvalidInput" && error.Message == "不支持的操作。") { return null; }
        if (!ResultAnnotationFilters.ResponseMatches(request.AnnotationFilter, page.AnnotationBoundary) || page.Items is null || page.Items.Length > request.PageSize || page.Boundary < 0 || page.FoundTotal < 0 || page.UndeterminedTotal < 0 ||
            request.Boundary is { } boundary && page.Boundary != boundary || page.HasMore && page.Items.Length == 0 ||
            page.Items.Any(item => item is null || item.JobId != request.JobId || string.IsNullOrEmpty(item.Id) || string.IsNullOrEmpty(item.Path) ||
                item.Sequence <= 0 || item.Sequence > page.Boundary || !ContentReadFailureContract.IsValid(item) || item.RuleResults is null || item.RuleResults.Any(rule => rule is null || rule.RuleId is null)))
            throw new InvalidDataException("返回的首批结果无法确认，请重试。");
        return page;
    }
    public async Task<PreviewResponse> PreviewAsync(PreviewRequest request, CancellationToken token = default)
    {
        PreviewLayoutContract.Validate(request);
        var response = await CallAsync<PreviewResponse>("preview", request, token).ConfigureAwait(false);
        try { PreviewLayoutContract.Validate(response, request); }
        catch (ArgumentException error) { throw new InvalidDataException("预览内容无法确认，请重新查看。", error); }
        return response;
    }
    public async Task<PreviewFindResponse> FindInFileAsync(PreviewFindRequest request, CancellationToken token = default)
    {
        PreviewFindLayoutContract.Validate(request);
        var result = await CallAsync<PreviewFindResponse>("findInFile", request, token).ConfigureAwait(false);
        try { PreviewFindLayoutContract.Validate(result, request); }
        catch (ArgumentException error) { throw new InvalidDataException("查找结果无法确认，请重新查看。", error); }
        return result;
    }
    public async Task<HitNavigationResponse> NavigateHitsAsync(HitNavigationRequest request, CancellationToken token = default)
    {
        HitNavigationContract.Validate(request);
        var result = await CallAsync<HitNavigationResponse>("navigateHits", request, token).ConfigureAwait(false);
        try { HitNavigationContract.Validate(result, request); }
        catch (ArgumentException error) { throw new InvalidDataException("返回的文件位置无法确认，请重试。", error); }
        return result;
    }
    public Task<VisualPreviewResponse> VisualPreviewAsync(VisualPreviewRequest request, CancellationToken token = default) =>
        CallAsync<VisualPreviewResponse>("visualPreview", request, token);
    public Task<JobInfo> PauseAsync(string id) => CallAsync<JobInfo>("pause", new JobCommand(id));
    public Task<JobInfo> PauseVerifiedAsync(string id, DateTimeOffset started) => CallAsync<JobInfo>("pauseVerified", new VerifiedJobCommand(id, started));
    public Task<JobInfo> ResumeAsync(string id) => CallAsync<JobInfo>("resume", new JobCommand(id));
    public Task<JobInfo> ResumeRecoveryVerifiedAsync(string id, DateTimeOffset started) => CallAsync<JobInfo>("resumeRecoveryVerified", new VerifiedJobCommand(id, started));
    public Task<JobInfo> ResumePausedAsync(string id) => CallAsync<JobInfo>("resumePaused", new JobCommand(id));
    public Task<JobInfo> ResumePausedVerifiedAsync(string id, DateTimeOffset started) => CallAsync<JobInfo>("resumePausedVerified", new VerifiedJobCommand(id, started));
    public Task<JobInfo> StopAsync(string id) => CallAsync<JobInfo>("stop", new JobCommand(id));
    public Task<JobInfo> StopVerifiedAsync(string id, DateTimeOffset started) => CallAsync<JobInfo>("stopVerified", new VerifiedJobCommand(id, started));
    public Task<RuleSet[]> RulesAsync() => CallAsync<RuleSet[]>("rules", new { });
    public Task<RuleSnapshot> RulesSnapshotAsync() => RulesSnapshotAsync(CancellationToken.None);
    public async Task<RuleSnapshot> RulesSnapshotAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var snapshot = await CallAsync<RuleSnapshot>("ruleSnapshot", new { }, cancellationToken).ConfigureAwait(false);
        if (snapshot.Rules is null) throw new InvalidDataException("规则读取结果无法确认，请重新打开软件。");
        RuleSaveContract.ValidateHash(snapshot.Token);
        return snapshot;
    }
    public async Task<RuleSaveResponse> SaveRulesIfUnchangedAsync(string baseline, RuleSet[] rules)
    {
        ArgumentNullException.ThrowIfNull(baseline);
        ArgumentNullException.ThrowIfNull(rules);
        RuleSaveContract.ValidateHash(baseline);
        if (rules.Length > RuleSaveContract.MaximumRules || rules.Any(rule => rule is null || string.IsNullOrWhiteSpace(rule.Id) ||
            rule.Id.Length > 256 || string.IsNullOrWhiteSpace(rule.Name) || rule.Condition is null))
            throw new ArgumentException("规则集名称、标识或条件无效，请检查后再保存。");
        ValidateRuleNamesForSave(rules);
        foreach (var rule in rules)
            ScanPathTextContract.ValidateRequest(new ScanRequest { SelectedRules = [rule] });
        var expectedIds = rules.Select(rule => rule.Id).ToHashSet(StringComparer.Ordinal);
        if (expectedIds.Count != rules.Length) throw new ArgumentException("规则集标识重复，请重新选择后再保存。");
        var expectedSources = rules.ToDictionary(rule => rule.Id, rule => (rule.NameTextSource, rule.BodyTextSource), StringComparer.Ordinal);
        var expectedSettings = rules.ToDictionary(rule => rule.Id, rule =>
            (rule.Name, rule.MatchCase, rule.NameScope, rule.NameMatchCase, rule.NameOnly, rule.BodyFileListSnapshot,
                rule.Condition.IncludeFileName, rule.Condition.IncludeFolderPath, rule.Condition.BodyLines, rule.Condition.BodyLineByLine), StringComparer.Ordinal);
        var expectedTextConditions = rules.ToDictionary(rule => rule.Id, rule =>
            (CheckName: rule.NameTextSource is not null || CanCompareNameCondition(rule.NameCondition),
             Name: rule.NameCondition is null ? rule.NameTextSource is null ? null :
                 throw new ArgumentException("名称词表缺少对应条件，请重新检查。") :
                 rule.NameTextSource is not null || CanCompareNameCondition(rule.NameCondition)
                    ? RuleTextSource.NameKey(rule.NameCondition) : null,
             Body: rule.BodyTextSource is not null || rule.BodyFileListSnapshot is not null ||
                 CanCompareBodyCondition(rule.Condition)
                    ? RuleTextSource.BodyKey(rule.Condition) : null), StringComparer.Ordinal);
        var command = new RuleSaveCommand(baseline, rules) { SupportsTextSources = true, SupportsLegacyRowCounting = true,
            SupportsLegacyPerLine = true, SupportsFileListSources = true };
        var operation = rules.Any(rule => rule.NameTextSource is not null || rule.BodyTextSource is not null)
            ? "saveRulesWithText" : "saveRules";
        RuleSaveResponse response;
        try { response = await CallAsync<RuleSaveResponse>(operation, command).ConfigureAwait(false); }
        catch (SearchServiceException error) when (error.Code == RuleTextPreservationException.Code)
        { throw new RuleTextPreservationException(); }
        // A service error can be produced after the database commit, for example during readback.
        // Only an explicit conflict response establishes that this save did not occur.
        catch (SearchServiceException error)
        { throw new IOException("规则保存结果无法确认，请重新打开软件后检查。", error); }
        ValidateRuleSaveReply(response);
        if (!response.Saved) throw new RuleSaveConflictException(new(response.Rules, response.Token));
        if (expectedIds.Count != response.Rules.Length || !expectedIds.SetEquals(response.Rules.Select(rule => rule.Id)))
            throw new InvalidDataException("规则保存结果无法确认，请重新打开软件。");
        if (response.Rules.Any(rule =>
        {
            var source = expectedSources[rule.Id];
            return !Equals(source.NameTextSource, rule.NameTextSource) || !Equals(source.BodyTextSource, rule.BodyTextSource);
        }))
            throw new InvalidDataException("规则保存结果无法确认，请重新打开软件。");
        if (response.Rules.Any(rule => expectedSettings[rule.Id] !=
            (rule.Name, rule.MatchCase, rule.NameScope, rule.NameMatchCase, rule.NameOnly, rule.BodyFileListSnapshot,
                rule.Condition.IncludeFileName, rule.Condition.IncludeFolderPath, rule.Condition.BodyLines, rule.Condition.BodyLineByLine)))
            throw new InvalidDataException("规则保存结果无法确认，请重新打开软件。");
        bool changedTextCondition;
        try
        {
            changedTextCondition = response.Rules.Any(rule =>
            {
                var expected = expectedTextConditions[rule.Id];
                return expected.CheckName && (expected.Name is null ? rule.NameCondition is not null :
                    rule.NameCondition is null || expected.Name != RuleTextSource.NameKey(rule.NameCondition)) ||
                    expected.Body is not null && expected.Body != RuleTextSource.BodyKey(rule.Condition);
            });
        }
        catch (Exception error) when (error is ArgumentException or JsonException or InvalidOperationException or NotSupportedException)
        { throw new InvalidDataException("规则保存结果无法确认，请重新打开软件。", error); }
        if (changedTextCondition)
            throw new InvalidDataException("规则保存结果无法确认，请重新打开软件。");
        return response;
    }

    private static bool CanCompareNameCondition(NameCondition? condition)
    {
        if (condition is null) return true;
        var pending = new Stack<NameCondition>();
        pending.Push(condition);
        var nodes = 0;
        while (pending.TryPop(out var current))
        {
            if (current is null || ++nodes > NameCondition.MaximumNodes || current.WordList is not null ||
                current.WordListSource is not null || current.Children is null ||
                pending.Count + current.Children.Length > NameCondition.MaximumNodes - nodes) return false;
            foreach (var child in current.Children) pending.Push(child);
        }
        return true;
    }

    private static bool CanCompareBodyCondition(RuleCondition condition)
    {
        var pending = new Stack<RuleCondition>();
        pending.Push(condition);
        var nodes = 0;
        while (pending.TryPop(out var current))
        {
            if (current is null || ++nodes > 2048 || current.WordList is not null || current.WordListSource is not null ||
                current.FileHash is not null || current.Children is null || pending.Count + current.Children.Length > 2048 - nodes) return false;
            foreach (var child in current.Children) pending.Push(child);
        }
        return true;
    }

    internal static void ValidateRuleNamesForSave(IEnumerable<RuleSet> rules)
    {
        if (rules.Any(rule => rule?.Name is { Length: > 100 }))
            throw new ArgumentException("规则集名称最多100个字符（部分特殊符号按两个计算），请缩短后再保存。");
    }

    internal static void ValidateRuleSaveReply(RuleSaveResponse? response)
    {
        const string message = "规则保存结果无法确认，请重新打开软件。";
        if (response?.Rules is null || response.Rules.Length > RuleSaveContract.MaximumRules || response.Rules.Any(rule => rule is null ||
            string.IsNullOrWhiteSpace(rule.Id) || rule.Id.Length > 256 || string.IsNullOrWhiteSpace(rule.Name) || rule.Name.Length > 200 || rule.Condition is null) ||
            response.Rules.Select(rule => rule.Id).Distinct(StringComparer.Ordinal).Count() != response.Rules.Length)
            throw new InvalidDataException(message);
        try { RuleSaveContract.ValidateHash(response.Token); }
        catch (ArgumentException error) { throw new InvalidDataException(message, error); }
    }
    public Task<bool> ShutdownAsync() => CallAsync<bool>("quit", new { });
}

public sealed class RuleSaveConflictException(RuleSnapshot current) : InvalidOperationException("已保存的规则发生变化，当前修改未保存。")
{
    public RuleSnapshot Current { get; } = current;
}

public sealed class SearchServiceException : Exception
{
    public SearchServiceException(string message, string? code) : base(message)
    {
        Code = code;
        if (code == "ReadCleanupFailed") Data["ReadCleanupFailure"] = true;
    }
    public string? Code { get; }
    public bool IsProtocolMismatch => Code == "ProtocolMismatch" ||
        Code == "OperationFailed" && Message == "软件组件版本不一致，请重新打开软件。";
}
