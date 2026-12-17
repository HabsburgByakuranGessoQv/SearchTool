using System.Security.Cryptography;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using Search.Application;
using Search.Engine;
using Search.Contracts;
using Search.Infrastructure.WindowsSandbox;
using Search.Infrastructure.Files;
using Search.Infrastructure.Runtime;
using static Search.Infrastructure.Runtime.ReaderFaultPolicy;

namespace Search.Infrastructure.Reading;

[SupportedOSPlatform("windows")]
public sealed partial class LocalContentReader : IContentReader, ILocalContentPathGuard
{
    private const string DocumentProvider = "document:segments-v1";
    private const string ReaderWorkspaceFullReason = "文档读取暂时不可用，文件未检查。";
    private const long DocumentSourceLimit = 128L * 1024 * 1024;
    private static readonly SemaphoreSlim DocumentGate = new(1);
    private readonly string assets;
    private readonly string scratchRoot;
    private readonly ISourceReadLimiter sourceReads;
    private readonly bool enableAsciiEarly;
    private readonly string? readerDataDirectory;
    private readonly FileStream? readerWriterLock;
    private readonly bool prepareRecoveryWorkspace;
    private readonly object readerSessionGate = new();
    private readonly object sourceGate = new();
    private readonly HashSet<TrackedSourceLease> trackedSources = [];
    private OwnedStaging.ReaderResourceSession? readerSession;
    private bool readerClosing;

    static LocalContentReader() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    public LocalContentReader(string? assetsDirectory = null, string? temporaryRoot = null, ISourceReadLimiter? sourceReadLimiter = null)
        : this(assetsDirectory, temporaryRoot, sourceReadLimiter, false) { }

    public LocalContentReader(string? assetsDirectory, string? temporaryRoot, ISourceReadLimiter? sourceReadLimiter, bool enableAsciiEarly)
    {
        assets = Path.GetFullPath(assetsDirectory ?? Path.Combine(AppContext.BaseDirectory, "reader"));
        scratchRoot = Path.GetFullPath(temporaryRoot ?? Path.Combine(Path.GetTempPath(), "FileSearch", "ReaderWorkspace"));
        this.enableAsciiEarly = enableAsciiEarly;
        sourceReads = sourceReadLimiter ?? SourceReadLimiter.Unlimited;
    }

    // The Host retains the writer lock until admission has stopped and the reader is closed.
    public LocalContentReader(string? assetsDirectory, string? temporaryRoot, ISourceReadLimiter? sourceReadLimiter,
        bool enableAsciiEarly, string dataDirectory, FileStream writerLock)
        : this(assetsDirectory, temporaryRoot, sourceReadLimiter, enableAsciiEarly, dataDirectory, writerLock, false) { }

    public LocalContentReader(string? assetsDirectory, string? temporaryRoot, ISourceReadLimiter? sourceReadLimiter,
        bool enableAsciiEarly, string dataDirectory, FileStream writerLock, bool prepareRecoveryWorkspace)
        : this(assetsDirectory, temporaryRoot, sourceReadLimiter, enableAsciiEarly)
    {
        readerDataDirectory = dataDirectory ?? throw new ArgumentNullException(nameof(dataDirectory));
        readerWriterLock = writerLock ?? throw new ArgumentNullException(nameof(writerLock));
        this.prepareRecoveryWorkspace = prepareRecoveryWorkspace;
        InitializeDocumentParseCachePreference();
    }

    public void PrepareRecoveryWorkspace(CancellationToken cancellationToken)
    {
        if (!prepareRecoveryWorkspace) throw new InvalidOperationException("未选择准备备用读取空间。");
        EnterReaderSessionGate(cancellationToken);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (readerClosing || readerSession is not null || readerDataDirectory is null || readerWriterLock is null)
                throw new InvalidOperationException("读取组件会话不可用于准备备用空间。");
            var session = new OwnedStaging.ReaderResourceSession(readerDataDirectory, assets, readerWriterLock);
            readerSession = session;
            try { session.PrepareRecoveryWorkspace(); }
            catch
            {
                if (ReferenceEquals(readerSession, session) && session.CanRetryAfterInitializationFailure) readerSession = null;
                throw;
            }
        }
        finally { Monitor.Exit(readerSessionGate); }
    }

    private void EnterReaderSessionGate(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        while (!Monitor.TryEnter(readerSessionGate, 100)) cancellationToken.ThrowIfCancellationRequested();
    }

    private OwnedStaging.ReaderResourceSession? GetConfiguredReaderSession(CancellationToken cancellationToken) =>
        GetConfiguredReaderSessionForPurpose(ReaderAssetPurpose.Java, cancellationToken);

    private OwnedStaging.ReaderResourceSession? GetConfiguredReaderSessionForPurpose(
        ReaderAssetPurpose purpose, CancellationToken cancellationToken)
    {
        EnterReaderSessionGate(cancellationToken);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (readerClosing) throw new IOException("读取组件正在关闭，请稍后重试。");
            if (readerDataDirectory is null || readerWriterLock is null) return null;
            if (readerSession is not null) { readerSession.EnsureReady(); return readerSession; }
            OwnedStaging.ReaderResourceSession Initialize()
            {
                var session = new OwnedStaging.ReaderResourceSession(readerDataDirectory, assets, readerWriterLock);
                readerSession = session;
                try { session.InitializeForPurpose(purpose); return session; }
                catch
                {
                    if (ReferenceEquals(readerSession, session) && session.CanRetryAfterInitializationFailure) readerSession = null;
                    throw;
                }
            }
            try { return Initialize(); }
            catch (OwnedStaging.ReaderWorkspace.ReaderSessionCapacityException error)
                when (error.MayCreateRecovery && readerSession is null)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var preparer = new OwnedStaging.ReaderResourceSession(readerDataDirectory, assets, readerWriterLock);
                readerSession = preparer;
                try
                {
                    preparer.PrepareRecoveryWorkspace(createOnly: true);
                    var closed = preparer.BeginCloseAfterDrained();
                    if (!closed.IsCompletedSuccessfully || !closed.Result)
                    {
                        if (closed.IsFaulted) _ = closed.Exception;
                        throw new IOException("备用读取空间的准备状态无法确认。");
                    }
                }
                catch
                {
                    if (ReferenceEquals(readerSession, preparer) && preparer.CanRetryAfterInitializationFailure) readerSession = null;
                    throw;
                }
                readerSession = null;
                cancellationToken.ThrowIfCancellationRequested();
                return Initialize();
            }
        }
        finally { Monitor.Exit(readerSessionGate); }
    }

    // The reservation owns the borrowed, verified asset tree until its worker has
    // exited. Refuse the unconfigured fallback for MCP content reads.
    internal async Task<(ReaderWorkerAssets Assets, string Scratch)> BorrowMcpWorkerAssetsAsync(WorkerReservation reservation, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(reservation);
        token.ThrowIfCancellationRequested();
        var purpose = ReaderAssetLayout.HasNativeTextMarker(assets)
            ? ReaderAssetPurpose.NativeTextWorker : ReaderAssetPurpose.TextWorker;
        var session = GetConfiguredReaderSessionForPurpose(purpose, token)
            ?? throw new IOException("读取组件会话不可用。");
        var root = await BorrowReaderAssetsAsync(session, reservation, purpose, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return (purpose == ReaderAssetPurpose.NativeTextWorker
            ? ReaderWorkerAssets.NativeTextFromVerifiedStage(root)
            : ReaderWorkerAssets.FromVerifiedStage(root, "text-worker"), scratchRoot);
    }

    private static Task<string> BorrowReaderAssetsAsync(OwnedStaging.ReaderResourceSession session,
        WorkerReservation reservation, ReaderAssetPurpose purpose, CancellationToken cancellationToken) =>
        reservation.AcquireAssetAsync(session.AssetOwner(purpose), token => session.BorrowAsync(purpose, token), cancellationToken);

    // Call only after stopping admission and draining every reading operation.
    public Task<bool> BeginCloseReaderAfterDrained()
    {
        CloseReadingConfigurations();
        lock (readerSessionGate)
        {
            readerClosing = true;
            if (readerDataDirectory is null || readerWriterLock is null)
                return Task.FromException<bool>(new InvalidOperationException("读取组件会话未配置，无法确认关闭状态。"));
            if (HasTrackedSources()) return Task.FromResult(false);
            WorkerReservation.RetryStagingAfterDrained(this);
            if (WorkerReservation.HasOutstanding(this)) return Task.FromResult(false);
            if (parseCacheCloseAttempt is null || parseCacheCloseAttempt.IsCompletedSuccessfully && !parseCacheCloseAttempt.Result)
                parseCacheCloseAttempt = CloseReaderWithParseCacheAsync();
            return parseCacheCloseAttempt;
        }
    }

    private bool HasTrackedSources() { lock (sourceGate) return trackedSources.Count != 0; }

    internal TrackedSourceLease RegisterTrackedSource()
    {
        var tracked = new TrackedSourceLease(this);
        lock (readerSessionGate)
        {
            if (readerClosing) throw new IOException("读取组件正在关闭，请稍后重试。");
            lock (sourceGate) trackedSources.Add(tracked);
        }
        return tracked;
    }

    // Dormant MCP path: ownership transfers to this operation, which retains it until the underlying read really ends.
    internal Task<byte[]> ReadPinnedAsync(Search.Infrastructure.Files.McpPinnedPath path, long offset, int count, CancellationToken token) =>
        McpPinnedReadOperation.ReadAsync(this, path, sourceReads, offset, count, token);

    private void ConfirmSourceReleased(TrackedSourceLease tracked)
    {
        lock (sourceGate)
            if (!trackedSources.Remove(tracked)) throw new InvalidOperationException("读取文件的资源归属不一致。");
    }

    internal sealed class TrackedSourceLease(LocalContentReader owner) : IAsyncDisposable
    {
        private readonly object gate = new();
        private IAsyncDisposable? resource;
        private Task? close;

        internal bool HasOpenFile
        {
            get { lock (gate) return close is null && resource is FileStream; }
        }

        internal FileStream OpenRead(string path)
        {
            lock (gate)
            {
                if (resource is not null || close is not null) throw new InvalidOperationException("读取文件的资源已交接。");
                var stream = OpenLocalSource(path);
                resource = stream;
                return stream;
            }
        }

        internal void Attach(IAsyncDisposable value)
        {
            ArgumentNullException.ThrowIfNull(value);
            lock (gate)
            {
                if (resource is not null || close is not null) throw new InvalidOperationException("读取文件的资源已交接。");
                resource = value;
            }
        }

        public ValueTask DisposeAsync()
        {
            TaskCompletionSource? start = null;
            Task result;
            lock (gate)
            {
                if (close is null)
                {
                    start = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    close = start.Task;
                }
                result = close;
            }
            if (start is not null) _ = CloseAsync(start);
            return new ValueTask(result);
        }

        private async Task CloseAsync(TaskCompletionSource result)
        {
            try
            {
                if (resource is not null) await resource.DisposeAsync().ConfigureAwait(false);
                owner.ConfirmSourceReleased(this);
                result.TrySetResult();
            }
            catch (Exception error) { result.TrySetException(error); }
        }
    }

    internal static ContentReadFailureKind? DocumentFailureKind(string? reason) => reason is
        "UnsupportedLegacyWord" or "UnsupportedLegacySpreadsheet" ? ContentReadFailureKind.UnsupportedFormat : null;

    private static void CheckReadFailure(Exception error)
    {
        var inspected = ScanSessionFault(error);
        if (inspected.Fatal is { } fatal)
        {
            if (!ReferenceEquals(fatal, error)) NoteSessionFault(fatal, "ReadFailure", error);
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(fatal).Throw();
        }
        if (inspected.Incomplete) throw new InvalidOperationException("读取故障无法确认。", error);
        if (LegacySnapshotCleanup.HasUnconfirmedCleanup(error))
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
    }

    public Task<PreviewResponse> PreviewAsync(ResultItem item, PreviewRequest request, CancellationToken cancellationToken) =>
        PreviewAsync(item, request, default, cancellationToken);

    public async Task<PreviewResponse> PreviewAsync(ResultItem item, PreviewRequest request, TextReadOptions options, CancellationToken cancellationToken)
    {
        ArchiveMemberContract.RequireOrdinaryResult(item);
        options = ResultContentReadOptions.Select(options, item);
        var observation = new PreviewObservation();
        PreviewResponse response;
        try { response = await PreviewCoreAsync(item, request, cancellationToken, observation, options: options).ConfigureAwait(false); }
        catch (OperationCanceledException error) { CheckReadFailure(error); throw; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            CheckReadFailure(error);
            cancellationToken.ThrowIfCancellationRequested();
            if (observation.Changed is { } changed) response = changed;
            else
            {
                var state = ObserveScratchSource(item, cancellationToken, observation.Before);
                var sourceChanged = state is ScratchSourceState.Missing or ScratchSourceState.ChangedDuring ||
                    !request.CurrentSource && state == ScratchSourceState.Changed;
                var reason = state switch
                {
                    ScratchSourceState.Missing => "文件已不存在，原结果已失效。",
                    ScratchSourceState.ChangedDuring => "读取时文件发生变化，请重新检查。",
                    ScratchSourceState.Changed when !request.CurrentSource => "文件已变化，请重新检查。",
                    ScratchSourceState.Unavailable => "无法确认文件状态，请检查文件位置和权限。",
                    _ => "暂时无法读取文件内容，请稍后重试。"
                };
                if (request.ExpectedLayoutHash is not null && !sourceChanged) throw new ArgumentException(reason, error);
                response = new("", request.Offset, false, sourceChanged, reason, []) { ContentStatus = PreviewContentStatus.Unavailable };
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (request.ExpectedLayoutHash is not null) PreviewLayoutContract.Validate(response, request);
        // Saved document locations are historical evidence, not an assertion about the current text.
        return request.ExpectedLayoutHash is null && DocumentRecord.IsDocument(item.Provider) &&
            !(request.BindContentIdentity && response.ContentStatus == PreviewContentStatus.Unavailable)
                ? response with { Locations = item.Locations.Take(200).ToArray() } : response;
    }

    private sealed class PreviewObservation
    {
        public SourceStamp? Before { get; set; }
        public PreviewResponse? Changed { get; private set; }
        public PreviewResponse Remember(PreviewResponse response)
        {
            if (response.SourceChanged || response.ContentIdentityChanged || response.ContentLayoutChanged)
                Changed = new("", response.Offset, false, response.SourceChanged, response.Reason, [])
                {
                    ContentStatus = PreviewContentStatus.Unavailable,
                    ContentIdentityChanged = response.ContentIdentityChanged,
                    ContentLayoutChanged = response.ContentLayoutChanged
                };
            return response;
        }
    }

    private async Task<PreviewResponse> PreviewCoreAsync(ResultItem item, PreviewRequest request, CancellationToken cancellationToken,
        PreviewObservation observation, ContentReadSession? stagedSession = null, string? firstSourceHash = null,
        ContentReadSession? firstSession = null, bool asciiPrefix = false, TextReadOptions options = default)
    {
        PreviewLayoutContract.Validate(request);
        if (request.Offset < 0 || request.Characters is < 1 or > 65536) throw new ArgumentOutOfRangeException(nameof(request));
        ValidateExpectedIdentity(request.ExpectedSourceHash, request.ExpectedProvider);
        cancellationToken.ThrowIfCancellationRequested();
        try { item = item with { Path = LocalSourcePathPolicy.ValidateEnumerated(item.Path) }; }
        catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException)
        { CheckReadFailure(error); cancellationToken.ThrowIfCancellationRequested(); return new("", request.Offset, false, false, "无法读取这个位置，请重新选择文件或文件夹", []) { ContentStatus = PreviewContentStatus.Unavailable }; }
        SourceStamp? beforeScratch = null;
        if (stagedSession is null)
        {
            try { observation.Before = beforeScratch = SourceStamp.Read(item.Path); }
            catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException)
            {
                CheckReadFailure(error);
                cancellationToken.ThrowIfCancellationRequested();
                var state = ObserveScratchSource(item, cancellationToken);
                if (state is ScratchSourceState.Missing or ScratchSourceState.ChangedDuring)
                    return observation.Remember(new("", request.Offset, false, true,
                        state == ScratchSourceState.Missing ? "文件已不存在，原结果已失效。" : "文件已变化，请重新检查。", []) { ContentStatus = PreviewContentStatus.Unavailable });
            }
        }
        else beforeScratch = observation.Before;
        var session = stagedSession ?? await OpenAsync(item.Path, options, cancellationToken).ConfigureAwait(false);
        if (stagedSession is null)
            return await WithReadSessionAsync(session, cancellationToken,
                () => PreviewInSessionAsync(item, request, cancellationToken, observation, session, beforeScratch, firstSourceHash, firstSession, asciiPrefix)).ConfigureAwait(false);
        return await PreviewInSessionAsync(item, request, cancellationToken, observation, session, beforeScratch, firstSourceHash, firstSession, asciiPrefix).ConfigureAwait(false);
    }

    private async Task<PreviewResponse> PreviewInSessionAsync(ResultItem item, PreviewRequest request, CancellationToken cancellationToken,
        PreviewObservation observation, ContentReadSession session, SourceStamp? beforeScratch, string? firstSourceHash, ContentReadSession? firstSession, bool asciiPrefix)
    {
        if (session.SourceChangedDuringRead)
            return observation.Remember(new("", request.Offset, false, true, "读取时文件发生变化，请重新检查。", []) { ContentStatus = PreviewContentStatus.Unavailable });
        var unavailable = session.Coverage is ReadCoverage.Unreadable or ReadCoverage.NotScanned;
        if (session is BufferedSession { ScratchUnavailable: true })
        {
            var state = ObserveScratchSource(item, cancellationToken, beforeScratch);
            if (beforeScratch is null && state is not (ScratchSourceState.Missing or ScratchSourceState.ChangedDuring)) state = ScratchSourceState.Unavailable;
            var scratchChanged = state is ScratchSourceState.Missing or ScratchSourceState.ChangedDuring || !request.CurrentSource && state == ScratchSourceState.Changed;
            var reason = state switch
            {
                ScratchSourceState.Missing => "文件已不存在，原结果已失效",
                ScratchSourceState.ChangedDuring => "文件已变化，读取组件暂不可用",
                ScratchSourceState.Changed when !request.CurrentSource => "文件已变化，读取组件暂不可用",
                ScratchSourceState.Unavailable => "无法确认文件状态，读取组件暂不可用",
                _ => "读取组件暂不可用，文件内容无法确认"
            };
            if (request.ExpectedLayoutHash is not null && !scratchChanged) throw new ArgumentException(reason);
            return observation.Remember(new("", request.Offset, false, scratchChanged, reason, []) { ContentStatus = PreviewContentStatus.Unavailable });
        }
        if ((session.Protected || unavailable) && (request.BindContentIdentity || request.ExpectedSourceHash is not null))
        {
            var source = ObserveScratchSource(item, cancellationToken, beforeScratch);
            if (source is ScratchSourceState.Missing or ScratchSourceState.ChangedDuring || !request.CurrentSource && source == ScratchSourceState.Changed)
                return observation.Remember(new("", request.Offset, false, true, source == ScratchSourceState.Missing
                    ? "文件已不存在，原结果已失效。" : "文件已变化，当前内容无法预览。", []) { ContentStatus = PreviewContentStatus.Unavailable });
            if (source == ScratchSourceState.Unavailable)
                return new("", request.Offset, false, false, "无法确认文件当前位置，请重新选择。", []) { ContentStatus = PreviewContentStatus.Unavailable };
            var reason = string.IsNullOrWhiteSpace(session.Reason) ? "暂时无法读取当前内容" : session.Reason.TrimEnd('。');
            return new("", request.Offset, false, false, reason + "；无法确认文件内容是否变化。", []) { ContentStatus = PreviewContentStatus.Unavailable };
        }
        var ranges = request.BindContentIdentity ? session.MatchRanges.ToArray() : Array.Empty<ContentRange>();
        using var boundReader = request.BindContentIdentity || session.Provider == "text" && item.Locations.Length > 0
            ? new NavigationLayoutReader(session.Reader) : null;
        var previewReader = (TextReader?)boundReader ?? session.Reader;
        var text = new StringBuilder(request.Characters + (request.BindContentIdentity ? 2 : 0));
        var captureStart = request.BindContentIdentity && request.Offset > 0 ? request.Offset - 1 : request.Offset;
        var captureLimit = request.Offset > long.MaxValue - request.Characters - 1
            ? long.MaxValue : request.Offset + request.Characters + 1;
        var buffer = new char[8192]; long consumed = 0; var hasMore = false;
        int read;
        while ((read = await previewReader.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false)) != 0)
        {
            if (request.BindContentIdentity)
            {
                var from = (int)Math.Clamp(captureStart - consumed, 0, read);
                var to = (int)Math.Clamp(captureLimit - consumed, 0, read);
                if (to > from) text.Append(buffer, from, to - from);
            }
            else
            {
                var from = (int)Math.Clamp(request.Offset - consumed, 0, read);
                var count = Math.Min(read - from, request.Characters - text.Length);
                if (count > 0) text.Append(buffer, from, count);
                if (read - from > count) hasMore = true;
            }
            consumed += read;
        }
        if (firstSourceHash is not null && session.SourceHash is { } secondHash &&
            !StringComparer.OrdinalIgnoreCase.Equals(firstSourceHash, secondHash))
            return observation.Remember(new("", request.Offset, false, true, "读取时文件内容已变化，请重新检查。", []) { ContentStatus = PreviewContentStatus.Unavailable });
        if (firstSession is not null && !asciiPrefix && TextRetryGuard.MayReadAsciiPrefix(firstSession, session))
        {
            ContentReadSession? prefix;
            try { prefix = await ((ITextEncodingRetry)firstSession).OpenAsciiPrefixRetryAsync(cancellationToken).ConfigureAwait(false); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { CheckReadFailure(error); cancellationToken.ThrowIfCancellationRequested(); throw; }
            if (prefix is null) return new("", request.Offset, false, false, "读取时文件内容无法确认，请重新检查。", []) { ContentStatus = PreviewContentStatus.Unavailable };
            return await WithReadSessionAsync(prefix, cancellationToken,
                () => PreviewCoreAsync(item, request, cancellationToken, observation, prefix, firstSourceHash, firstSession, true)).ConfigureAwait(false);
        }
        if (asciiPrefix && (firstSession is null || !TextRetryGuard.ConfirmAsciiPrefix(firstSession, session)))
            return new("", request.Offset, false, false, "文件文字内容无法确认，请重新检查。", []) { ContentStatus = PreviewContentStatus.Unavailable };
        if (firstSourceHash is not null && !asciiPrefix && (session.Coverage != ReadCoverage.Complete || session.SourceHash is null))
            return new("", request.Offset, false, false, "文件文字内容无法确认，请重新检查。", []) { ContentStatus = PreviewContentStatus.Unavailable };
        if (session is ITextEncodingRetry { HasUndecodableUnmarkedText: true } failed)
        {
            if (!failed.SourceStayedStable || !ValidHash(session.SourceHash))
                return new("", request.Offset, false, false, "读取时文件内容无法确认，请重新检查。", []) { ContentStatus = PreviewContentStatus.Unavailable };
            ContentReadSession? retry;
            try { retry = await failed.OpenStrictGbRetryAsync(cancellationToken).ConfigureAwait(false); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { CheckReadFailure(error); cancellationToken.ThrowIfCancellationRequested(); throw; }
            if (retry is null || session.SourceHash is null)
            {
                if (retry is null) return new("", request.Offset, false, false, "读取时文件内容无法确认，请重新检查。", []) { ContentStatus = PreviewContentStatus.Unavailable };
                return await WithReadSessionAsync(retry, cancellationToken, () => Task.FromResult(new PreviewResponse("", request.Offset, false, false,
                    "读取时文件内容无法确认，请重新检查。", []) { ContentStatus = PreviewContentStatus.Unavailable })).ConfigureAwait(false);
            }
            return await WithReadSessionAsync(retry, cancellationToken,
                () => PreviewCoreAsync(item, request, cancellationToken, observation, retry, session.SourceHash, session)).ConfigureAwait(false);
        }
        SourceStamp current;
        try { current = SourceStamp.Read(item.Path); }
        catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException)
        {
            CheckReadFailure(error);
            cancellationToken.ThrowIfCancellationRequested();
            var source = ObserveScratchSource(item, cancellationToken, beforeScratch);
            if (source is ScratchSourceState.Missing or ScratchSourceState.ChangedDuring || !request.CurrentSource && source == ScratchSourceState.Changed)
                return observation.Remember(new("", request.Offset, false, true, source == ScratchSourceState.Missing
                    ? "文件已不存在，原结果已失效。" : "文件已变化，请重新检查。", []) { ContentStatus = PreviewContentStatus.Unavailable });
            if (request.ExpectedLayoutHash is not null) throw new ArgumentException("无法确认文件状态，请重新查看。", error);
            return new("", request.Offset, false, false, "无法确认文件当前位置，请重新选择。", []) { ContentStatus = PreviewContentStatus.Unavailable };
        }
        var changed = beforeScratch is not null && beforeScratch != current || !request.CurrentSource &&
            (current.Length != item.Size || current.Modified != item.Modified.UtcDateTime ||
             item.SourceHash is not null && session.SourceHash is not null && !StringComparer.OrdinalIgnoreCase.Equals(item.SourceHash, session.SourceHash));
        if (changed) observation.Remember(new("", request.Offset, false, true, "文件已变化，当前内容无法预览。", []) { ContentStatus = PreviewContentStatus.Unavailable });
        var layoutChanged = !unavailable && session.Provider == DocumentProvider && item.Provider is { } previous &&
            DocumentRecord.IsDocument(previous) && previous != DocumentProvider;
        var status = session.Protected ? PreviewContentStatus.Unavailable : session.ContentStatusAt(request.Offset);
        string? boundHash = null, boundProvider = null, boundLayout = null;
        string? readLayout = null;
        if (boundReader is not null && ValidHash(session.SourceHash) && session.Provider is ("text" or "document:segments-v1"))
        {
            try { readLayout = boundReader.FinishIntrinsic(session, ranges, cancellationToken); }
            catch (InvalidDataException error) { CheckReadFailure(error); cancellationToken.ThrowIfCancellationRequested(); }
        }
        if (request.BindContentIdentity)
        {
            if (status != PreviewContentStatus.Available)
                return observation.Remember(new("", request.Offset, false, changed, changed ? "文件已变化，当前内容无法预览。" : session.Reason ?? "暂时无法读取当前内容，请重新读取。", []) { ContentStatus = PreviewContentStatus.Unavailable });
            if (readLayout is not null)
            {
                boundLayout = readLayout; boundHash = session.SourceHash; boundProvider = session.Provider;
            }
            if (request.ExpectedSourceHash is not null)
            {
                if (boundHash is null || boundProvider is null || boundLayout is null)
                    return new("", request.Offset, false, false, "暂时无法确认内容，请重新读取。", []) { ContentStatus = PreviewContentStatus.Unavailable };
                if (!StringComparer.OrdinalIgnoreCase.Equals(request.ExpectedSourceHash, session.SourceHash))
                    return observation.Remember(new("", request.Offset, false, false, "文件内容已变化，请重新读取。", [])
                        { ContentStatus = PreviewContentStatus.Unavailable, ContentIdentityChanged = true });
                if (!StringComparer.Ordinal.Equals(request.ExpectedProvider, session.Provider))
                    return observation.Remember(new("", request.Offset, false, false, "读取方式已变化，请重新读取。", [])
                        { ContentStatus = PreviewContentStatus.Unavailable, ContentLayoutChanged = true });
                if (!string.Equals(request.ExpectedContentLayoutHash, boundLayout, StringComparison.OrdinalIgnoreCase))
                    return observation.Remember(new("", request.Offset, false, false, "读取内容已变化，请重新读取。", [])
                        { ContentStatus = PreviewContentStatus.Unavailable, ContentLayoutChanged = true });
            }
        }
        else if (request.ExpectedSourceHash is not null && !IdentityMatches(request.ExpectedSourceHash, request.ExpectedProvider!, session))
            return observation.Remember(new("", request.Offset, false, true, "文件内容或读取方式已变化，请重新查找", []) { ContentStatus = PreviewContentStatus.Unavailable });
        if (request.BindContentIdentity)
        {
            if (request.Offset >= consumed) { text.Clear(); hasMore = false; }
            else
            {
                var start = (int)(request.Offset - captureStart);
                if (char.IsLowSurrogate(text[start]))
                    throw new ArgumentException("预览位置位于字符内部，请重新读取。");
                var length = Math.Min(text.Length - start, request.Characters);
                if (length > 0 && char.IsHighSurrogate(text[start + length - 1]))
                {
                    if (start + length >= text.Length || !char.IsLowSurrogate(text[start + length]))
                        throw new InvalidDataException("预览内容包含无法显示的字符。");
                    length--;
                }
                text.Remove(0, start); text.Length = length;
                if (!PreviewLayoutContract.WellFormed(text.ToString()))
                    throw new InvalidDataException("预览内容包含无法显示的字符。");
                hasMore = consumed > request.Offset + length;
            }
        }
        var textRecord = item.Provider == "text" || session.Provider == "text";
        var sameTextLayout = textRecord && item.Provider == "text" && session.Provider == "text" &&
            item.ScanLayoutIdentity is { Length: 67 } recorded && recorded.StartsWith("v1:", StringComparison.Ordinal) &&
            readLayout is not null && string.Equals(recorded[3..], readLayout, StringComparison.OrdinalIgnoreCase);
        var unconfirmedTextLocations = textRecord && item.Locations.Length > 0 && !sameTextLayout && !changed && !unavailable;
        var previewReason = changed ? unavailable ? "文件已变化，当前内容无法预览" : "文件已变化，显示的是当前内容" :
            layoutChanged ? "读取方式已调整，请重新检查这个文件" : session.Reason;
        if (unconfirmedTextLocations)
            previewReason = string.IsNullOrWhiteSpace(previewReason) ? "原位置无法确认，可查看本次读取中的匹配。" : previewReason + " 原位置无法确认，可查看本次读取中的匹配。";
        return observation.Remember(new(text.ToString(), request.Offset, hasMore, changed, previewReason,
            DocumentRecord.IsDocument(item.Provider) ? item.Locations.Take(200).ToArray() :
                changed || unavailable || layoutChanged || textRecord && !sameTextLayout ? [] : item.Locations.Take(200).ToArray())
            { ContentStatus = status, ContentSourceHash = boundHash, ContentProvider = boundProvider, ContentLayoutHash = boundLayout });
    }

    private async Task<ContentReadSession> OpenDocumentAsync(string path, string extension, CancellationToken cancellationToken, DocumentReadObservation observation, TextReadOptions options)
    {
        var rawParts = options.CompressedDocumentMode == CompressedDocumentReadMode.RawTextParts && RawDocumentReadProtocol.Supports(extension);
        try { LocalSourcePathPolicy.Validate(assets); }
        catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException)
        { CheckReadFailure(error); cancellationToken.ThrowIfCancellationRequested(); return new BufferedSession("", "document", ReadCoverage.Unreadable, "文档读取位置不可用，请重新选择", null); }
        // DocumentWorker writes its response to a file and does not need a console.
        // A console child would prevent the restricted job's cleanup from being confirmed.
        const string launcher = "javaw.exe";
        if (!File.Exists(Path.Combine(assets, "jre", "bin", launcher)) || !File.Exists(Path.Combine(assets, "classes", "DocumentWorker.class")))
            return new BufferedSession("", "document", ReadCoverage.Unreadable, "文档读取组件缺失，文件未检查", null);
        await DocumentGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        BufferedSession? pending = null;
        DocumentParseKey? cacheKey = null;
        DocumentParseCacheProbe? cacheProbe = null;
        ParsedDocument? cacheCandidate = null;
        var delivered = false;
        try
        {
            OwnedStaging? staging = null;
            FileStream? sourceLease = null;
            TrackedSourceLease? trackedSource = null;
            WorkerReservation? workerReservation = null;
            var stagingAttempted = false;
            Exception? operationFailure = null;
            try
            {
                workerReservation = WorkerReservation.Acquire(needsStaging: true, readerOwner: this);
                var newStaging = Path.Combine(scratchRoot, Guid.NewGuid().ToString("N"));
                if (!TryPrepareScratch(scratchRoot, cancellationToken))
                    return new BufferedSession("", "document", ReadCoverage.NotScanned, "文档读取组件暂不可用，文件未检查", null, scratchUnavailable: true);
                workerReservation.TrackStaging(newStaging);
                stagingAttempted = true;
                var inputName = "input" + extension.ToLowerInvariant();
                staging = OwnedStaging.Create(newStaging, Path.Combine(newStaging, inputName));
                var input = Path.Combine(staging.SessionDirectory, inputName);
                var before = SourceStamp.Read(path);
                if (before.Length > DocumentSourceLimit) return new BufferedSession("", "document", ReadCoverage.NotScanned, "文件过大，本次未读取正文", null);
                string hash;
                trackedSource = RegisterTrackedSource();
                sourceLease = trackedSource.OpenRead(path);
                if (sourceLease.Length > DocumentSourceLimit) return new BufferedSession("", "document", ReadCoverage.NotScanned, "文件过大，本次未读取正文", null);
                var destination = staging.CreateInput();
                Exception? copyFailure = null;
                try
                {
                    using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                    var buffer = new byte[65536]; int read; long copied = 0;
                    while ((read = await sourceReads.ReadAsync(sourceLease, buffer, cancellationToken).ConfigureAwait(false)) != 0)
                    {
                        if (read > DocumentSourceLimit - copied) return new BufferedSession("", "document", ReadCoverage.NotScanned, "文件过大，本次未读取正文", null);
                        copied += read;
                        digest.AppendData(buffer, 0, read);
                        await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                        SourceReadWaitContext.ReportProgress();
                    }
                    hash = Convert.ToHexString(digest.GetHashAndReset());
                }
                catch (Exception error) { copyFailure = error; throw; }
                finally
                {
                    try { await destination.DisposeAsync().ConfigureAwait(false); }
                    catch (Exception cleanup) { ThrowReadCleanupFailure(copyFailure, cleanup, cancellationToken); throw; }
                }
                if (before != SourceStamp.Read(path))
                {
                    observation.Changed = true;
                    return new BufferedSession("", "document", ReadCoverage.Partial, "读取时文件发生变化，请重新检查", hash,
                        contentStatus: PreviewContentStatus.Unavailable, sourceChangedDuringRead: true);
                }
                var assetSession = GetConfiguredReaderSession(cancellationToken);
                // Existing cache records do not carry verified unit kinds or
                // session-bound line provenance. Re-read only for the narrow
                // per-line legacy scenario; retain the cache for other requests.
                var needFreshUnits = options.RequireFreshSpreadsheetUnits && !rawParts &&
                    (SpreadsheetCommentExtension(extension) || extension.Equals(".ods", StringComparison.OrdinalIgnoreCase));
                bool CanUseCached(ParsedDocument? value) =>
                    value is not null && (!needFreshUnits || value.ConfirmedUnitKinds is not null && value.UnitProofVersion == 2);

                (cacheKey, cacheProbe) = await ReadParseCacheBeforeStagingAsync(assetSession, hash, extension, rawParts, cancellationToken).ConfigureAwait(false);
                string? workerAssets = null;
                if (!CanUseCached(cacheProbe?.Value))
                {
                    workerAssets = assetSession is null ? assets : await BorrowReaderAssetsAsync(assetSession,
                        workerReservation, ReaderAssetPurpose.Java, cancellationToken).ConfigureAwait(false);
                    cancellationToken.ThrowIfCancellationRequested();
                    // Raw markup has an independent profile; old body cache identities remain unchanged.
                    var verifiedKey = ParseCacheKey(hash, extension, workerReservation.AssetManifestSha256, rawParts);
                    if (verifiedKey != cacheKey || cacheProbe is null)
                        cacheProbe = await ReadParseCacheAsync(verifiedKey, cancellationToken).ConfigureAwait(false);
                    cacheKey = verifiedKey;
                }
                if (cacheProbe?.Value is { } cached && CanUseCached(cached))
                {
                    if (before != SourceStamp.Read(path))
                    {
                        observation.Changed = true;
                        return new BufferedSession("", "document", ReadCoverage.Partial, "读取时文件发生变化，请重新检查", hash,
                            contentStatus: PreviewContentStatus.Unavailable, sourceChangedDuringRead: true);
                    }
                    pending = FromParseCache(cached, trackedSource!, options.RequireFreshSpreadsheetUnits && !options.LineBreaks.IgnoreLineFeed,
                        options.LineBreaks);
                    if (cacheProbe.FromPersistence) cacheCandidate = cached;
                    sourceLease = null; trackedSource = null;
                }
                else
                {
                    if (workerAssets is null) throw new IOException("Reader worker assets were not acquired.");
                    var sandbox = new SandboxProcess(JavaRuntimePath.ScratchRoot(scratchRoot, workerAssets), workerReservation, restrictChildProcesses: assetSession is not null);
                    var sandboxResult = await WithDisposableAsync(sandbox, cancellationToken, async () =>
                    {
                        if (assetSession is null) sandbox.Grant(workerAssets, System.Security.AccessControl.FileSystemRights.ReadAndExecute, directory: true);
                        sandbox.Grant(input, System.Security.AccessControl.FileSystemRights.Read, directory: false);
                        var output = Path.Combine(sandbox.ScratchDirectory, "result.json");
                        var requestId = Guid.NewGuid().ToString("N");
                        string[] arguments = ["-Xmx192m", "-XX:MaxMetaspaceSize=96m", "-XX:ReservedCodeCacheSize=32m", "-XX:+UseSerialGC",
                            "-Djava.awt.headless=true", "-Djava.security.manager=OfflineNetworkGuard", "-Dfilesearch.local.drives=" + OfflineReaderDrives.For(workerAssets, sandbox.ScratchDirectory, input), "-Djava.io.tmpdir=" + sandbox.ScratchDirectory, "-Duser.home=" + sandbox.ScratchDirectory,
                            "-Djavax.xml.accessExternalDTD=", "-Djavax.xml.accessExternalSchema=", "-Djavax.xml.accessExternalStylesheet=",
                            .. JavaRuntimePath.WorkerArguments(sandbox, workerAssets, "DocumentWorker", input, output, requestId)];
                        if (rawParts) arguments = [.. arguments, "raw-parts"];
                        Interlocked.Increment(ref documentParserAttempts);
                        var outcome = await sandbox.RunAsync(Path.Combine(workerAssets, "jre", "bin", launcher), arguments, output, TimeSpan.FromSeconds(20), cancellationToken,
                            WindowsScanExecution.ReaderPriority).ConfigureAwait(false);
                        if (outcome.Failure is not null || outcome.ExitCode != 0 || !File.Exists(output))
                            return new BufferedSession("", "document", ReadCoverage.Unreadable,
                                outcome.Failure switch
                                {
                                    "ParserTimeout" => "读取文档超时，可稍后重查",
                                    "ContentLimitReached" => "文档内容超过本次读取限额",
                                    JavaRuntimePath.Unsupported => JavaRuntimePath.UnsupportedReason,
                                    _ => "文档读取中断，内容未检查完成"
                                }, hash);
                        if (new FileInfo(output).Length > 8 * 1024 * 1024) return InvalidProtocol(hash);
                        var responseStream = File.OpenRead(output);
                        return await WithAsyncDisposableAsync(responseStream, cancellationToken, async () =>
                        {
                            try
                            {
                                using var response = await JsonDocument.ParseAsync(responseStream, new JsonDocumentOptions { MaxDepth = 12 }, cancellationToken).ConfigureAwait(false);
                                var root = response.RootElement;
                                if (root.GetProperty("protocol").GetInt32() != 1 || root.GetProperty("requestId").GetString() != requestId || !root.GetProperty("terminal").GetBoolean())
                                    return InvalidProtocol(hash);
                                if (!SpreadsheetExtractedUnitProtocol.ValidIfPresent(root, extension, out var completeExtractedGroups, out var lineSafeUnits)) return InvalidProtocol(hash);
                                var status = root.GetProperty("status").GetString();
                                var reason = root.TryGetProperty("reason", out var why) ? why.GetString() : null;
                                var protectedSource = root.GetProperty("protectedSource").GetBoolean();
                                if (status == "failed") return new BufferedSession("", "document", ReadCoverage.Unreadable,
                                    reason == "PasswordRequired" ? "文件需要密码，本次未读取正文" :
                                    reason == "UnsupportedLegacyWord" ? "暂不支持读取这种旧版文档的正文" :
                                    reason == "UnsupportedLegacySpreadsheet" ? "暂不支持读取这种旧版表格的正文" :
                                    reason == "UnsupportedSpreadsheetTemplate" && (extension.Equals(".xltx", StringComparison.OrdinalIgnoreCase) ||
                                        extension.Equals(".xltm", StringComparison.OrdinalIgnoreCase)) ? "表格模板类型无法确认，本次未读取正文" :
                                    VisioReadProtocol.IsExtension(extension) ? "VSDX包结构损坏或包含尚不支持的页面/图形结构，本次未读取" :
                                    XlsbReadProtocol.IsExtension(extension) ? "XLSB工作簿损坏或包含尚不支持的二进制结构，本次未读取" :
                                    XpsReadProtocol.IsExtension(extension) ? "XPS包结构损坏或属于尚不支持的变体，本次未读取" :
                                    PstReadProtocol.IsExtension(extension) ? "PST仓库损坏或属于尚不支持的变体，本次未读取" :
                                    OggTagReadProtocol.IsExtension(extension) ? "OGG页结构或标签损坏，或属于尚不支持的映射，本次未读取" :
                                    FlacTagReadProtocol.IsExtension(extension) ? "FLAC标签损坏或属于尚不支持的变体，本次未读取" :
                                    MediaTagReadProtocol.IsExtension(extension) ? "媒体标签损坏或属于尚不支持的变体，本次未读取" :
                                    AudioTagReadProtocol.IsExtension(extension) ? "音频标签损坏或属于尚不支持的变体，本次未读取" :
                                    extension.Equals(".eml", StringComparison.OrdinalIgnoreCase) || extension.Equals(".msg", StringComparison.OrdinalIgnoreCase) || extension.Equals(".mbox", StringComparison.OrdinalIgnoreCase)
                                        ? "邮件损坏，或邮件内容暂不支持读取" : "文档损坏、受保护或暂时无法读取", hash, protectedSource: protectedSource,
                                    failureKind: protectedSource ? null : DocumentFailureKind(reason));
                                if (status is not ("complete" or "partial")) return InvalidProtocol(hash);
                                if (rawParts)
                                {
                                    var raw = RawDocumentReadProtocol.Read(root);
                                    var changed = before != SourceStamp.Read(path);
                                    observation.Changed |= changed;
                                    var rawDescription = changed ? ResultItem.ChangedDuringReadReason : RawDocumentReadProtocol.Description;
                                    if (!changed && reason == "ContentLimitReached") rawDescription += " 已达到本次读取限额。";
                                    if (cacheKey is not null && cacheProbe is not null && !changed && !protectedSource && reason == "RawDocumentPartsOnly")
                                        cacheCandidate = CaptureParseCache(raw.Text, rawDescription, hash, raw.Positions, [], false, cancellationToken);
                                    pending = new BufferedSession(raw.Text, DocumentProvider, ReadCoverage.Partial, rawDescription, hash,
                                        raw.Positions, protectedSource, trackedSource,
                                        changed ? PreviewContentStatus.Unavailable : PreviewContentStatus.Available, sourceChangedDuringRead: changed);
                                    sourceLease = null; trackedSource = null;
                                    return pending;
                                }
                                if (root.TryGetProperty("scope", out var unexpectedRawScope) && unexpectedRawScope.GetString() == RawDocumentReadProtocol.Scope)
                                    return InvalidProtocol(hash);
                                var text = new StringBuilder(); var positions = new List<(long Start, long End, string Label)>();
                                var spreadsheet = SpreadsheetCommentExtension(extension) || extension.Equals(".ods", StringComparison.OrdinalIgnoreCase);
                                var alternatives = new DocumentAlternativeGroups(spreadsheet, status == "partial");
                                var confirmedUnitKinds = lineSafeUnits ? new List<string>() : null;
                                foreach (var block in root.GetProperty("blocks").EnumerateArray())
                                {
                                    if (positions.Count >= 10000) return InvalidProtocol(hash);
                                    alternatives.Add(block, positions.Count);
                                    var content = block.GetProperty("text").GetString() ?? "";
                                    if (text.Length + content.Length + 1 > 1_010_000) return InvalidProtocol(hash);
                                    var start = text.Length; text.Append(content).Append('\n');
                                    positions.Add((start, text.Length, block.GetProperty("location").GetString() ?? "正文"));
                                    confirmedUnitKinds?.Add(block.GetProperty("kind").GetString() ?? throw new InvalidDataException("表格文本块类型无效。"));
                                }
                                var description = extension.ToLowerInvariant() switch
                                {
                                    ".doc" or ".dot" => "已读取旧版文档部分正文和表格；特殊内容、图片、批注等尚未检查",
                                    ".docx" or ".docm" or ".dotx" or ".dotm" => "已读取正文和表格；图片、批注等内容尚未检查",
                                    ".xlsx" or ".xlsm" or ".xltx" or ".xltm" or ".xls" or ".xlt" => "已读取单元格、公式和已保存的值；图形、批注等内容尚未检查",
                                    ".ppt" or ".pot" or ".pps" or ".pptx" or ".pptm" or ".potx" or ".potm" or ".ppsx" or ".ppsm" => "已读取幻灯片文字和表格；备注、图片等内容尚未检查",
                                    ".rtf" => "已读取文档文字；图片、嵌入对象等内容尚未检查",
                                    ".odt" or ".ott" => "已读取文档段落文字；图片、批注、注释和嵌入对象等内容尚未检查",
                                    ".odp" => "已读取幻灯片文字；备注、图片和嵌入对象等内容尚未检查",
                                    ".ods" => "已读取单元格文字、公式和已保存的值；图形、批注等内容尚未检查",
                                    ".epub" => "已按书内顺序读取章节文字；图片、脚本和其他资源尚未检查",
                                    ".mbox" => "已按 mboxrd 消息边界读取可确认的邮件头和正文；附件、其他邮箱变体和 Thunderbird 目录尚未检查",
                                    ".eml" or ".msg" => "已读取可识别的邮件头和正文文字；附件、部分格式及样式尚未检查",
                                    _ => "已读取文字；图片内容尚未检查"
                                };
                                if (extension.Equals(".mbox", StringComparison.OrdinalIgnoreCase) &&
                                    (!root.TryGetProperty("scope", out var mboxScope) || mboxScope.GetString() != "mboxrdMessages")) return InvalidProtocol(hash);
                                if (root.TryGetProperty("uncertainMbox", out var uncertainMbox))
                                {
                                    if (!extension.Equals(".mbox", StringComparison.OrdinalIgnoreCase) ||
                                        uncertainMbox.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return InvalidProtocol(hash);
                                    if (uncertainMbox.GetBoolean()) description += "；部分邮件或邮箱结构无法确认，未纳入查找";
                                }
                                if (root.TryGetProperty("scope", out var scope) && scope.GetString() == "legacyCellsAndSavedResults")
                                    description = "已读取旧版表格部分文字、数字和公式保存的值；部分显示格式、公式文字等尚未检查";
                                if (root.TryGetProperty("scope", out var legacyStoryScope) && legacyStoryScope.GetString() is "legacyWordParagraphs+headers+footers" or "legacyWordParagraphs+headers+footers+notes")
                                {
                                    if (!LegacyWordExtension(extension)) return InvalidProtocol(hash);
                                    description = legacyStoryScope.GetString() == "legacyWordParagraphs+headers+footers+notes"
                                        ? "已读取旧版文档部分正文、表格、已保存页眉页脚及可确认的脚注尾注；自定义注释标记、批注、文本框、图片及嵌入对象等尚未检查"
                                        : "已读取旧版文档部分正文、表格和已保存的页眉页脚；脚注、尾注、批注、文本框、图片及嵌入对象等尚未检查";
                                }
                                if (root.TryGetProperty("scope", out var odsCommentScope) && odsCommentScope.GetString() == "odsCells+comments")
                                {
                                    if (!extension.Equals(".ods", StringComparison.OrdinalIgnoreCase)) return InvalidProtocol(hash);
                                    description = "已读取单元格文字、公式、已保存的值及可确认的传统批注；图形、批注内表格和嵌入对象等尚未检查";
                                }
                                if (extension.Equals(".ott", StringComparison.OrdinalIgnoreCase) &&
                                    (!root.TryGetProperty("scope", out var templateScope) || templateScope.GetString() is not ("ottParagraphs+notes+comments" or "ottParagraphs+notes+comments+tables"))) return InvalidProtocol(hash);
                                if (root.TryGetProperty("scope", out var odtSupplementScope) && odtSupplementScope.GetString() is "odtParagraphs+notes+comments" or "ottParagraphs+notes+comments" or "odtParagraphs+notes+comments+tables" or "ottParagraphs+notes+comments+tables")
                                {
                                    if (!OdtTextExtension(extension) ||
                                        (odtSupplementScope.GetString() is "ottParagraphs+notes+comments" or "ottParagraphs+notes+comments+tables") != extension.Equals(".ott", StringComparison.OrdinalIgnoreCase)) return InvalidProtocol(hash);
                                    description = odtSupplementScope.GetString()!.EndsWith("+tables", StringComparison.Ordinal)
                                        ? "已读取文档段落及可确认的脚注、尾注、传统批注和其中普通表格段落；页眉页脚、重复/复杂注释表格、修订、图形及嵌入对象等尚未检查"
                                        : "已读取文档段落及可确认的脚注、尾注和传统批注；页眉页脚、注释表格、修订、图形及嵌入对象等尚未检查";
                                }
                                if (root.TryGetProperty("scope", out var odpNotesScope) && odpNotesScope.GetString() is "odpSlideText+notes" or "odpSlideText+notes+lists")
                                {
                                    if (!extension.Equals(".odp", StringComparison.OrdinalIgnoreCase)) return InvalidProtocol(hash);
                                    description = odpNotesScope.GetString() == "odpSlideText+notes+lists"
                                        ? "已读取幻灯片文字、可确认的备注正文及列表段落；自动列表编号、批注、图片、母版、备注表格及嵌入对象等尚未检查"
                                        : "已读取幻灯片文字和可确认的备注正文；批注、图片、母版、备注表格及嵌入对象等尚未检查";
                                }
                                if (root.TryGetProperty("scope", out var epubScope) && epubScope.GetString() == "epubSpineText+declaredFallbacks")
                                {
                                    if (!extension.Equals(".epub", StringComparison.OrdinalIgnoreCase)) return InvalidProtocol(hash);
                                    description = "已按书内顺序读取XHTML章节及明确声明的本地XHTML回退；图片、脚本、样式渲染及其他资源尚未检查";
                                }
                                if (root.TryGetProperty("scope", out var storyScope) && storyScope.GetString() is "body+tables+headers+footers" or "body+tables+headers+footers+comments" or "body+tables+headers+footers+comments+textboxes")
                                {
                                    if (!WordXmlExtension(extension))
                                        return InvalidProtocol(hash);
                                    description = storyScope.GetString() == "body+tables+headers+footers+comments+textboxes" ? "已读取正文、表格、可识别的已声明页眉页脚、传统批注及已保存文本框段落；新式回复线程、复杂文本框、图片、修订及嵌入对象等尚未检查" : storyScope.GetString() == "body+tables+headers+footers+comments"
                                        ? "已读取正文、表格、可识别的已声明页眉页脚和传统批注；新式回复线程、图片、文本框、修订及嵌入对象等尚未检查"
                                        : "已读取正文、表格和可识别的已声明页眉页脚；图片、批注、嵌入对象等尚未检查";
                                }
                                if (root.TryGetProperty("scope", out var legacyNotesScope) && legacyNotesScope.GetString() is "legacySlideTextAndTables+notes" or "legacySlideTextAndTables+notes+comments")
                                {
                                    if (!LegacySlideExtension(extension)) return InvalidProtocol(hash);
                                    description = legacyNotesScope.GetString() == "legacySlideTextAndTables+notes+comments"
                                        ? "已读取旧版幻灯片文字、表格、可确认的备注正文和传统批注；图片、母版及嵌入对象等尚未检查"
                                        : "已读取旧版幻灯片文字、表格和可确认的备注正文；批注、图片、母版及嵌入对象等尚未检查";
                                }
                                if (root.TryGetProperty("scope", out var notesScope) && notesScope.GetString() is "slideText+tables+notes" or "slideText+tables+notes+comments")
                                {
                                    if (!SlideXmlExtension(extension))
                                        return InvalidProtocol(hash);
                                    description = notesScope.GetString() == "slideText+tables+notes+comments"
                                        ? "已读取幻灯片文字、表格、可识别的备注正文和传统批注；现代评论线程、图片、母版及嵌入对象等尚未检查"
                                        : "已读取幻灯片文字、表格和可识别的备注正文；图片、批注、母版及嵌入对象等尚未检查";
                                }
                                if (root.TryGetProperty("scope", out var commentScope) && commentScope.GetString() == "cells+formulas+cachedValues+hiddenSheets+comments")
                                {
                                    if (!SpreadsheetCommentExtension(extension))
                                        return InvalidProtocol(hash);
                                    description = "已读取单元格、公式、已保存的值和可识别的传统批注；新式线程评论、图形及嵌入对象等尚未检查";
                                }
                                if (status == "partial") description = "已保留读取到的部分；文档内容超过本次读取限额";
                                description = ImageMetadataReadProtocol.Describe(root, extension) ?? description;
                                description = PdfTextReadProtocol.Describe(root, extension) ?? description;
                                description = AudioTagReadProtocol.Describe(root, extension) ?? description;
                                description = MediaTagReadProtocol.Describe(root, extension) ?? description;
                                description = FlacTagReadProtocol.Describe(root, extension) ?? description;
                                description = OggTagReadProtocol.Describe(root, extension) ?? description;
                                description = PstReadProtocol.Describe(root, extension) ?? description;
                                description = XpsReadProtocol.Describe(root, extension) ?? description;
                                description = XlsbReadProtocol.Describe(root, extension) ?? description;
                                description = VisioReadProtocol.Describe(root, extension) ?? description;
                                if (root.TryGetProperty("uncertainLineBreak", out var lineBreak))
                                {
                                    if (!LegacyWordExtension(extension) || lineBreak.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                                        return InvalidProtocol(hash);
                                    if (lineBreak.GetBoolean()) description += "；部分换行处未连续查找";
                                }
                                if (root.TryGetProperty("uncertainLegacyWordStories", out var legacyStories))
                                {
                                    if (!LegacyWordExtension(extension) || legacyStories.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                                        return InvalidProtocol(hash);
                                    if (legacyStories.GetBoolean()) description += "；部分页眉页脚范围无法确认或超过限额，未纳入查找";
                                }
                                if (root.TryGetProperty("uncertainLegacyWordNotes", out var legacyWordNotes))
                                {
                                    if (!LegacyWordExtension(extension) || legacyWordNotes.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                                        return InvalidProtocol(hash);
                                    if (legacyWordNotes.GetBoolean()) description += "；部分脚注尾注的引用或文字范围无法确认或超过限额，未纳入查找";
                                }
                                if (root.TryGetProperty("uncertainOdsComments", out var odsComments))
                                {
                                    if (!extension.Equals(".ods", StringComparison.OrdinalIgnoreCase) || odsComments.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                                        return InvalidProtocol(hash);
                                    if (odsComments.GetBoolean()) description += "；部分批注位置、身份或结构无法确认，未纳入查找";
                                }
                                if (root.TryGetProperty("uncertainOdtSupplements", out var odtSupplements))
                                {
                                    if (!OdtTextExtension(extension) || odtSupplements.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                                        return InvalidProtocol(hash);
                                    if (odtSupplements.GetBoolean()) description += "；部分脚注尾注或批注身份、结构无法确认，未纳入查找";
                                }
                                if (root.TryGetProperty("uncertainOdpNotes", out var odpNotes))
                                {
                                    if (!extension.Equals(".odp", StringComparison.OrdinalIgnoreCase) || odpNotes.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                                        return InvalidProtocol(hash);
                                    if (odpNotes.GetBoolean()) description += "；部分备注结构或文字无法确认，未纳入查找";
                                }
                                if (root.TryGetProperty("uncertainDocxInline", out var inline))
                                {
                                    if ((!WordXmlExtension(extension)) ||
                                        inline.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return InvalidProtocol(hash);
                                    if (inline.GetBoolean()) description += "；部分内容未检查或未连续查找";
                                }
                                if (root.TryGetProperty("uncertainDocxComments", out var wordComments))
                                {
                                    if ((!WordXmlExtension(extension)) ||
                                        wordComments.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return InvalidProtocol(hash);
                                    if (wordComments.GetBoolean()) description += "；部分批注锚点或关系无法确认，未纳入查找";
                                }
                                if (root.TryGetProperty("uncertainSpreadsheetComments", out var comments))
                                {
                                    if (!SpreadsheetCommentExtension(extension) ||
                                        comments.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return InvalidProtocol(hash);
                                    if (comments.GetBoolean()) description += "；部分批注位置或关系无法确认，未纳入查找";
                                }
                                if (root.TryGetProperty("uncertainSlideComments", out var slideComments))
                                {
                                    if ((!LegacySlideExtension(extension) && !SlideXmlExtension(extension)) ||
                                        slideComments.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return InvalidProtocol(hash);
                                    if (slideComments.GetBoolean()) description += "；部分演示批注身份或关系无法确认，未纳入查找";
                                }
                                if (root.TryGetProperty("uncertainSlideNotes", out var slideNotes))
                                {
                                    if ((!LegacySlideExtension(extension) && !SlideXmlExtension(extension)) ||
                                        slideNotes.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return InvalidProtocol(hash);
                                    if (slideNotes.GetBoolean()) description += "；部分备注关系无法确认，未纳入查找";
                                }
                                if (root.TryGetProperty("uncertainSlideText", out var slideText))
                                {
                                    if (!LegacySlideExtension(extension) || slideText.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                                        return InvalidProtocol(hash);
                                    if (slideText.GetBoolean()) description += "；部分文字无法确认，未纳入查找";
                                }
                                var changedDuringRead = before != SourceStamp.Read(path);
                                observation.Changed |= changedDuringRead;
                                if (changedDuringRead) description = "读取时文件发生变化，请重新检查";
                                var extractedText = text.ToString();
                                var extractedAlternatives = alternatives.Finish();
                                if (cacheKey is not null && cacheProbe is not null && !changedDuringRead && !protectedSource && status == "complete")
                                    cacheCandidate = CaptureParseCache(extractedText, description, hash, positions,
                                        extractedAlternatives, spreadsheet, cancellationToken,
                                        confirmedUnitKinds, lineSafeUnits ? 2 : 0);
                                pending = new BufferedSession(extractedText, DocumentProvider, ReadCoverage.Partial, description, hash, positions, protectedSource, trackedSource,
                                    changedDuringRead ? PreviewContentStatus.Unavailable : PreviewContentStatus.Available, sourceChangedDuringRead: changedDuringRead,
                                    alternatives: extractedAlternatives, alternativeGroupsConfirmed: spreadsheet && (status == "complete" || completeExtractedGroups),
                                    // Document sessions historically use synthetic LF boundaries.
                                    // Do not authorize the new line proof if the frozen request
                                    // explicitly ignores LF, even when the worker claim is valid.
                                    confirmedSpreadsheetUnits: lineSafeUnits && options.RequireFreshSpreadsheetUnits && !options.LineBreaks.IgnoreLineFeed,
                                    spreadsheetUnitKinds: confirmedUnitKinds, lineBreaks: options.LineBreaks);
                                sourceLease = null; // The pending session owns the lease until it can be handed to the caller.
                                trackedSource = null;
                                return pending;
                            }
                            catch (JsonException error) { CheckReadFailure(error); cancellationToken.ThrowIfCancellationRequested(); return InvalidProtocol(null); }
                            catch (KeyNotFoundException error) { CheckReadFailure(error); cancellationToken.ThrowIfCancellationRequested(); return InvalidProtocol(null); }
                            catch (InvalidOperationException error) { CheckReadFailure(error); cancellationToken.ThrowIfCancellationRequested(); return InvalidProtocol(null); }
                            catch (InvalidDataException error) { CheckReadFailure(error); cancellationToken.ThrowIfCancellationRequested(); return InvalidProtocol(null); }
                            // GetInt32/GetInt64 can reject a syntactically valid JSON
                            // number that is out of range or not an integer. Treat a
                            // malformed worker response as an unreadable document,
                            // not an exception escaping into the overall scan.
                            catch (FormatException error) { CheckReadFailure(error); cancellationToken.ThrowIfCancellationRequested(); return InvalidProtocol(null); }
                            catch (OverflowException error) { CheckReadFailure(error); cancellationToken.ThrowIfCancellationRequested(); return InvalidProtocol(null); }
                        }).ConfigureAwait(false);
                    }).ConfigureAwait(false);
                    cancellationToken.ThrowIfCancellationRequested();
                    if (pending is null) return sandboxResult;
                }
            }
            catch (Exception error) { operationFailure = error; throw; }
            finally
            {
                Exception? cleanupFailure = null;
                try { if (trackedSource is not null) await trackedSource.DisposeAsync().ConfigureAwait(false); }
                catch (Exception error) { cleanupFailure = error; }
                var stagingComplete = !stagingAttempted;
                try
                {
                    if (staging is not null && workerReservation?.StagingCleanupAllowed == true)
                    {
                        stagingComplete = staging.TryDeleteAfterWorker();
                        if (stagingComplete) staging.Dispose();
                        else workerReservation.DeferStaging(staging);
                    }
                }
                catch (Exception error) { cleanupFailure = cleanupFailure is null ? error : new AggregateException(cleanupFailure, error); }
                if (!stagingComplete && cleanupFailure is null)
                    cleanupFailure = new IOException("读取组件资源尚未安全释放。");
                try { if (workerReservation is not null) { workerReservation.CompleteStaging(stagingComplete); workerReservation.Dispose(); } }
                catch (Exception error) { cleanupFailure = cleanupFailure is null ? error : new AggregateException(cleanupFailure, error); }
                try { DocumentGate.Release(); }
                catch (Exception error) { cleanupFailure = cleanupFailure is null ? error : new AggregateException(cleanupFailure, error); }
                if (cleanupFailure is not null)
                {
                    ThrowReadCleanupFailure(operationFailure, cleanupFailure, cancellationToken);
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(cleanupFailure).Throw();
                }
            }
            cancellationToken.ThrowIfCancellationRequested();
            // Publish only after worker, staging and reservation cleanup succeeded.
            await StoreParseCacheAsync(cacheKey, cacheCandidate, cacheProbe, cancellationToken).ConfigureAwait(false);
            delivered = true;
            return pending!;
        }
        catch (Exception original)
        {
            var abandoned = pending;
            pending = null;
            if (abandoned is not null)
            {
                try { await abandoned.DisposeAsync().ConfigureAwait(false); }
                catch (Exception cleanup)
                {
                    ThrowReadCleanupFailure(original, cleanup, cancellationToken);
                    throw;
                }
            }
            throw;
        }
        finally
        {
            if (!delivered && pending is not null)
            {
                try { await pending.DisposeAsync().ConfigureAwait(false); }
                catch (Exception cleanup)
                {
                    var inspected = ScanSessionFault(cleanup);
                    if (inspected.Fatal is { } fatal)
                    {
                        if (!ReferenceEquals(fatal, cleanup)) NoteSessionFault(fatal, "DocumentSessionCleanupFailure", cleanup);
                        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(fatal).Throw();
                    }
                    throw new InvalidOperationException(inspected.Incomplete
                        ? "文档读取清理故障链无法完全检查。" : "文档读取清理失败。", cleanup);
                }
            }
        }
    }

    private static BufferedSession InvalidProtocol(string? hash) => new("", "document", ReadCoverage.Unreadable, "文档读取结果不完整，文件未检查完成", hash);

    private sealed class BufferedSession : ContentReadSession, IConfirmedSpreadsheetUnits
    {
        private readonly StringReader reader;
        private readonly IReadOnlyList<(long Start, long End, string Label)> positions;
        private readonly TrackedSourceLease? sourceLease;
        private readonly bool confirmedSpreadsheetUnits;
        private readonly IReadOnlyList<string> spreadsheetUnitKinds;
        private int disposed;
        public BufferedSession(string text, string provider, ReadCoverage coverage, string? reason, string? hash,
            IReadOnlyList<(long Start, long End, string Label)>? positions = null, bool protectedSource = false, TrackedSourceLease? sourceLease = null,
            PreviewContentStatus contentStatus = PreviewContentStatus.Unavailable, bool scratchUnavailable = false, bool sourceChangedDuringRead = false,
            IReadOnlyList<ContentAlternativeGroup>? alternatives = null, bool alternativeGroupsConfirmed = false,
            ContentReadFailureKind? failureKind = null, bool confirmedSpreadsheetUnits = false,
            IReadOnlyList<string>? spreadsheetUnitKinds = null, TextLineBreaks lineBreaks = default)
        {
            reader = new ImmutableReader(text); Provider = provider; Coverage = coverage; Reason = reason; SourceHash = hash;
            FailureKind = failureKind;
            this.positions = confirmedSpreadsheetUnits ? Array.AsReadOnly((positions ?? []).ToArray()) : positions ?? [];
            Protected = protectedSource; this.sourceLease = sourceLease;
            ContentStatus = protectedSource ? PreviewContentStatus.Unavailable : contentStatus;
            ScratchUnavailable = scratchUnavailable;
            SourceChangedDuringRead = sourceChangedDuringRead;
            this.confirmedSpreadsheetUnits = confirmedSpreadsheetUnits;
            LineBreaks = confirmedSpreadsheetUnits ? lineBreaks : default;
            if (confirmedSpreadsheetUnits && (spreadsheetUnitKinds is null || spreadsheetUnitKinds.Count != this.positions.Count))
                throw new InvalidDataException("表格文本块与位置数量不一致。");
            this.spreadsheetUnitKinds = confirmedSpreadsheetUnits ? Array.AsReadOnly(spreadsheetUnitKinds!.ToArray()) : [];
            AlternativeGroups = confirmedSpreadsheetUnits
                ? Array.AsReadOnly((alternatives ?? []).Select(group => group with { }).ToArray()) : alternatives ?? [];
            AlternativeGroupsConfirmed = alternativeGroupsConfirmed;
            var ranges = this.positions.Select(part => new ContentRange(part.Start, checked((int)(part.End - part.Start - 1)))).ToArray();
            MatchRanges = confirmedSpreadsheetUnits ? Array.AsReadOnly(ranges) : ranges;
        }
        public override TextReader Reader => reader;
        public override TextLineBreaks LineBreaks { get; }
        public override string Provider { get; }
        public override ReadCoverage Coverage { get; }
        public override string? Reason { get; }
        public override ContentReadFailureKind? FailureKind { get; }
        public override string? SourceHash { get; }
        public override bool Protected { get; }
        public bool ScratchUnavailable { get; }
        public override bool SourceChangedDuringRead { get; }
        public override PreviewContentStatus? ContentStatus { get; }
        public override bool HasCompleteExtractedSnapshot => Volatile.Read(ref disposed) == 0 && sourceLease?.HasOpenFile == true &&
            Provider == DocumentProvider && AlternativeGroupsConfirmed &&
            !Protected && !SourceChangedDuringRead && ContentStatus == PreviewContentStatus.Available &&
            SourceHash is { Length: 64 } hash && hash.All(char.IsAsciiHexDigit);
        bool IConfirmedSpreadsheetUnits.HasConfirmedEmittedUnits => confirmedSpreadsheetUnits && Volatile.Read(ref disposed) == 0 &&
            sourceLease is not null && HasCompleteExtractedSnapshot;
        IReadOnlyList<string> IConfirmedSpreadsheetUnits.ConfirmedUnitKinds =>
            ((IConfirmedSpreadsheetUnits)this).HasConfirmedEmittedUnits ? spreadsheetUnitKinds : [];
        public override IReadOnlyList<ContentRange> MatchRanges { get; }
        public override IReadOnlyList<ContentAlternativeGroup> AlternativeGroups { get; }
        public override bool AlternativeGroupsConfirmed { get; }
        public override string? DescribeOffset(long offset)
        {
            var low = 0; var high = positions.Count - 1;
            while (low <= high)
            {
                var middle = low + (high - low) / 2;
                var position = positions[middle];
                if (offset < position.Start) high = middle - 1;
                else if (offset >= position.End) low = middle + 1;
                else return position.Label ?? base.DescribeOffset(offset);
            }
            return base.DescribeOffset(offset);
        }
        public override async ValueTask DisposeAsync()
        {
            Interlocked.Exchange(ref disposed, 1);
            reader.Dispose(); if (sourceLease is not null) await sourceLease.DisposeAsync().ConfigureAwait(false);
        }
    }

    private sealed class ImmutableReader(string text) : StringReader(text), IImmutableContentReader
    {
        public string ImmutableContent { get; } = text;
    }

    private enum ScratchSourceState { Unchanged, Changed, ChangedDuring, Missing, Unavailable }
    private sealed class ScratchSetupFailure(Exception inner) : Exception("读取组件工作目录不可用。", inner);

    private static bool TryPrepareScratch(string root, CancellationToken token, bool requireNew = false)
    {
        try { SandboxProcess.CreatePrivateDirectory(root, requireNew); return true; }
        catch (OperationCanceledException error) when (error.CancellationToken == token && token.IsCancellationRequested && error.InnerException is null) { throw; }
        catch (OperationCanceledException error) { throw ScratchFailure(error); }
        catch (Exception error) when (error is ArgumentException or UnauthorizedAccessException or IOException or
            System.Security.SecurityException or System.ComponentModel.Win32Exception)
        {
            if (error.InnerException is not null || token.IsCancellationRequested) throw ScratchFailure(error);
            return false;
        }
    }

    private static Exception ScratchFailure(Exception original)
    {
        // An incomplete chain remains a fault, never proof of cancellation or a file error.
        var pending = new Stack<Exception>(); var seen = new HashSet<Exception>(ReferenceEqualityComparer.Instance);
        pending.Push(original);
        while (pending.TryPop(out var current))
        {
            if (!seen.Add(current)) continue;
            if (seen.Count > 64) break;
            if (current is OutOfMemoryException or AccessViolationException or StackOverflowException or System.Runtime.InteropServices.SEHException)
            {
                if (!ReferenceEquals(current, original))
                {
                    try { current.Data["ScratchOriginalFailure"] = original; } catch { }
                }
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(current).Throw();
            }
            if (current is AggregateException aggregate)
            {
                foreach (var child in aggregate.InnerExceptions)
                {
                    if (pending.Count + seen.Count >= 64) return new ScratchSetupFailure(original);
                    pending.Push(child);
                }
            }
            else if (current.InnerException is { } inner) pending.Push(inner);
        }
        return new ScratchSetupFailure(original);
    }

    private static ScratchSourceState ObserveScratchSource(ResultItem item, CancellationToken token, SourceStamp? before = null)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            var attributes = File.GetAttributes(LocalSourcePathPolicy.Validate(item.Path));
            token.ThrowIfCancellationRequested();
            if ((attributes & FileAttributes.Directory) != 0) return ScratchSourceState.ChangedDuring;
            var current = SourceStamp.Read(item.Path);
            token.ThrowIfCancellationRequested();
            if (before is not null && before != current) return ScratchSourceState.ChangedDuring;
            return current.Length != item.Size || current.Modified != item.Modified.UtcDateTime
                ? ScratchSourceState.Changed : ScratchSourceState.Unchanged;
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        { if (error.InnerException is not null) throw ScratchFailure(error); token.ThrowIfCancellationRequested(); return ScratchSourceState.Missing; }
        catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException)
        { if (error.InnerException is not null) throw ScratchFailure(error); token.ThrowIfCancellationRequested(); return ScratchSourceState.Unavailable; }
    }

    private sealed record SourceStamp(long Length, DateTime Modified, DateTime Created)
    {
        public static SourceStamp Read(string path)
        { var file = new FileInfo(LocalSourcePathPolicy.Validate(path)); return new(file.Length, file.LastWriteTimeUtc, file.CreationTimeUtc); }
    }

    private sealed class TextSession : ContentReadSession, ITextEncodingRetry
    {
        private readonly string path;
        private readonly LocalContentReader owner;
        private readonly SourceStamp stamp;
        private readonly HashingStream stream;
        private readonly TrackedSourceLease sourceLease;
        private readonly object disposeGate = new();
        private Task? disposeTask;
        private readonly ISourceReadLimiter sourceReads;
        private readonly TextReadOptions options;
        private readonly bool unmarked, forcedGb, asciiPrefixOnly, enableAsciiEarly, sampleAllAscii, asciiObservation, manualEncoding;
        private readonly string initialEncoding;
        private readonly CancellationToken cancellationToken;
        private readonly TextReader decoder;
        private readonly TrackingReader reader;
        private readonly TextSourceObservation? observation;
        private readonly TextSourceObservation? previous;
        private readonly List<long> lineStarts = [0];
        private bool previousChunkEndsWithCr;
        private long characters;
        private bool ended;
        private bool disposed, interrupted, decodingFailed, unexpectedNul;
        private ReadCoverage coverage = ReadCoverage.Partial;
        private string? reason = "内容尚未读取完毕";
        private string? hash;
        private bool? observedSourceChanged;
        private PreviewContentStatus? contentStatus;
        private bool sourceStayedStable, identityChangedDuringRead;
        private TextSession(LocalContentReader owner, string path, SourceStamp stamp, HashingStream stream, TrackedSourceLease sourceLease, Encoding encoding, bool pendingAscii,
            TextSourceObservation? observation, TextSourceObservation? previous, CancellationToken cancellationToken,
            ISourceReadLimiter sourceReads, bool unmarked, bool forcedGb, bool asciiPrefixOnly, bool? inheritedObservedSourceChanged,
            bool enableAsciiEarly, bool sampleAllAscii, bool asciiObservation, TextReadOptions options)
        {
            this.owner = owner; this.path = path; this.stamp = stamp; this.stream = stream; this.sourceLease = sourceLease;
            this.sourceReads = sourceReads; this.unmarked = unmarked; this.forcedGb = forcedGb;
            this.asciiPrefixOnly = asciiPrefixOnly;
            this.options = options;
            manualEncoding = options.Encoding != TextFileEncoding.Automatic;
            observedSourceChanged = inheritedObservedSourceChanged;
            this.enableAsciiEarly = enableAsciiEarly; this.sampleAllAscii = sampleAllAscii; this.asciiObservation = asciiObservation;
            var legacySevenBit = options.Encoding == TextFileEncoding.LegacySevenBit;
            initialEncoding = legacySevenBit ? LegacySevenBitReader.ObservationEncoding : encoding.WebName;
            this.observation = observation; this.previous = previous;
            this.cancellationToken = cancellationToken;
            decoder = asciiPrefixOnly ? new AsciiPrefixReader(stream) : pendingAscii ? new AsciiPendingReader(stream) : new StreamReader(stream, encoding, detectEncodingFromByteOrderMarks: false, bufferSize: 8192, leaveOpen: true);
            if (legacySevenBit) decoder = new LegacySevenBitReader(decoder);
            var byteLayout = unmarked ? LegacyTextByteLayout.None : encoding.CodePage switch
            {
                65001 => LegacyTextByteLayout.Utf8WithMark,
                1200 or 1201 => LegacyTextByteLayout.Utf16WithMark,
                _ => LegacyTextByteLayout.None
            };
            reader = new(this, byteLayout);
        }
        public static async Task<ContentReadSession> OpenAsync(LocalContentReader owner, string path, ISourceReadLimiter sourceReads, TextSourceObservation? previous,
            bool prepareObservation, CancellationToken ct, bool forceGb = false, SourceStamp? expectedStamp = null,
            TextHandleIdentity? expectedIdentity = null, bool asciiPrefixOnly = false, bool? inheritedObservedSourceChanged = null,
            bool enableAsciiEarly = false, bool asciiObservation = false, TextReadOptions options = default)
        {
            var sourceLease = owner.RegisterTrackedSource();
            HashingStream? hashing = null;
            try
            {
                var file = sourceLease.OpenRead(path);
                var stamp = SourceStamp.Read(path);
                if (expectedStamp is not null)
                {
                    var actualIdentity = TextHandleIdentity.Read(file.SafeFileHandle);
                    if (stamp != expectedStamp || expectedIdentity?.FileIdentity is { } expectedFile &&
                        actualIdentity.FileIdentity is { } actualFile && expectedFile != actualFile ||
                        expectedIdentity?.ChangeTime is { } expectedChange && actualIdentity.ChangeTime is { } actualChange && expectedChange != actualChange)
                        throw new IOException("读取时文件发生变化，请重新检查。");
                }
                var sample = new byte[Math.Min(65536L, file.Length)]; var count = 0;
                while (count < sample.Length)
                {
                    var n = await sourceReads.ReadAsync(file, sample.AsMemory(count), ct).ConfigureAwait(false);
                    if (n == 0) break;
                    count += n;
                    SourceReadWaitContext.ReportProgress();
                }
                var sampleAllAscii = count == 65536 && sample.AsSpan(0, count).IndexOfAnyInRange((byte)128, byte.MaxValue) < 0;
                var encoding = options.Encoding;
                var manual = encoding != TextFileEncoding.Automatic;
                var markForDeclaration = DetectMark(sample.AsSpan(0, count));
                var declaration = manual ? null : XmlDeclaredEncoding.Read(path, sample.AsSpan(0, count),
                    markForDeclaration?.Encoding, markForDeclaration?.Bom ?? 0);
                if (declaration?.Error is { } declarationError)
                {
                    await sourceLease.DisposeAsync().ConfigureAwait(false);
                    return new BufferedSession("", "text", ReadCoverage.Unreadable, declarationError, null);
                }
                (Encoding Encoding, int Bom, bool PendingAscii)? detected;
                if (manual)
                {
                    var selected = ExplicitEncoding(encoding);
                    var mark = DetectMark(sample.AsSpan(0, count));
                    if (mark is { } actual && actual.Encoding.CodePage != selected.CodePage)
                    {
                        await sourceLease.DisposeAsync().ConfigureAwait(false);
                        return new BufferedSession("", "text", ReadCoverage.Unreadable, "文件的编码标记与所选编码不同，请检查编码设置。", null);
                    }
                    var testControls = mark is null && (encoding is TextFileEncoding.Utf8 or TextFileEncoding.Gb18030 or
                        TextFileEncoding.Windows1252 or TextFileEncoding.LegacySevenBit);
                    var mask = encoding == TextFileEncoding.LegacySevenBit ? LegacySevenBitReader.Mask : byte.MaxValue;
                    detected = testControls && HasBinaryControls(sample.AsSpan(0, count), mask) ? null : (selected, mark?.Bom ?? 0, false);
                }
                else if (declaration?.Encoding is { } declared)
                    detected = (declared, declaration.Bom, false);
                else detected = Detect(sample.AsSpan(0, count), count == file.Length);
                if (detected is null)
                { await sourceLease.DisposeAsync().ConfigureAwait(false); return new BufferedSession("", "text", ReadCoverage.Unreadable, "文件不是可读取的文字内容", null); }
                // A declaration is authoritative even without a BOM. Never retry
                // its bad bytes as GB18030 or certify an encoding-neutral prefix.
                var unmarked = detected.Value.Bom == 0 && declaration is null;
                if (forceGb)
                {
                    if (!unmarked) throw new IOException("文件编码标记发生变化，请重新检查。");
                    detected = (Encoding.GetEncoding("GB18030", EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback), 0, false);
                }
                var observation = prepareObservation && (stamp.Length > 65536 || previous is not null)
                    ? ObserveOpenedText(file, stamp, sample.AsSpan(0, count), detected.Value.Encoding) : null;
                if (observation is not null && encoding == TextFileEncoding.LegacySevenBit)
                    observation = observation with { Encoding = LegacySevenBitReader.ObservationEncoding };
                file.Position = 0;
                long? prefixBytes = previous?.PrefixBytes ?? (enableAsciiEarly && sampleAllAscii && observation is not null ? 65536L : null);
                hashing = new HashingStream(file, sourceReads, ct, prefixBytes);
                if (detected.Value.Bom != 0) await hashing.ReadExactlyAsync(new byte[detected.Value.Bom], ct).ConfigureAwait(false);
                return new TextSession(owner, path, stamp, hashing, sourceLease, detected.Value.Encoding, detected.Value.PendingAscii,
                    observation, previous, ct, sourceReads, unmarked, forceGb, asciiPrefixOnly, inheritedObservedSourceChanged,
                    enableAsciiEarly, sampleAllAscii, asciiObservation, options);
            }
            catch (Exception original)
            {
                Exception? cleanupFailure = null;
                try { if (hashing is not null) await hashing.DisposeAsync().ConfigureAwait(false); }
                catch (Exception error) { cleanupFailure = error; }
                try { await sourceLease.DisposeAsync().ConfigureAwait(false); }
                catch (Exception error) { cleanupFailure = cleanupFailure is null ? error : new AggregateException(cleanupFailure, error); }
                if (cleanupFailure is not null && !ReferenceEquals(original, cleanupFailure))
                    ThrowReadCleanupFailure(original, cleanupFailure, ct);
                throw;
            }
        }
        private static Encoding ExplicitEncoding(TextFileEncoding encoding) => encoding switch
        {
            TextFileEncoding.Utf8 => new UTF8Encoding(false, true),
            TextFileEncoding.Utf16LittleEndian => new UnicodeEncoding(false, false, true),
            TextFileEncoding.Utf16BigEndian => new UnicodeEncoding(true, false, true),
            TextFileEncoding.Utf32LittleEndian => new UTF32Encoding(false, false, true),
            TextFileEncoding.Utf32BigEndian => new UTF32Encoding(true, false, true),
            TextFileEncoding.Gb18030 => Encoding.GetEncoding(54936, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback),
            TextFileEncoding.Windows1252 => Encoding.GetEncoding(1252, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback),
            TextFileEncoding.LegacySevenBit => Encoding.Latin1,
            _ => throw new ArgumentOutOfRangeException(nameof(encoding))
        };

        private static (Encoding Encoding, int Bom, bool PendingAscii)? DetectMark(ReadOnlySpan<byte> sample)
        {
            if (sample.StartsWith(new byte[] { 0xff, 0xfe, 0, 0 })) return (new UTF32Encoding(false, false, true), 4, false);
            if (sample.StartsWith(new byte[] { 0, 0, 0xfe, 0xff })) return (new UTF32Encoding(true, false, true), 4, false);
            if (sample.StartsWith(new byte[] { 0xff, 0xfe })) return (new UnicodeEncoding(false, false, true), 2, false);
            if (sample.StartsWith(new byte[] { 0xfe, 0xff })) return (new UnicodeEncoding(true, false, true), 2, false);
            if (sample.StartsWith(new byte[] { 0xef, 0xbb, 0xbf })) return (new UTF8Encoding(false, true), 3, false);
            return null;
        }

        private static bool HasBinaryControls(ReadOnlySpan<byte> sample, int mask)
        {
            var controls = 0;
            var limit = Math.Max(2, sample.Length / 100);
            foreach (var source in sample)
            {
                var value = source & mask;
                if (value == 0 || (value < 9 || value is > 13 and < 32) && ++controls > limit) return true;
            }
            return false;
        }

        private static (Encoding Encoding, int Bom, bool PendingAscii)? Detect(ReadOnlySpan<byte> sample, bool end)
        {
            if (DetectMark(sample) is { } marked) return marked;
            var controls = 0; var firstHigh = -1;
            for (var index = 0; index < sample.Length; index++)
            {
                var b = sample[index];
                if (b == 0) return null;
                if (b >= 128 && firstHigh < 0) firstHigh = index;
                if (b < 9 || b is > 13 and < 32) controls++;
            }
            if (controls > Math.Max(2, sample.Length / 100)) return null;
            // A UTF-8 lead at the end of the sample is not evidence that UTF-8
            // is valid: defer the choice until the missing bytes have arrived.
            var pendingAscii = !end && (firstHigh < 0 ||
                Rune.DecodeFromUtf8(sample[firstHigh..], out _, out _) == System.Buffers.OperationStatus.NeedMoreData);
            foreach (var encoding in new Encoding[] { new UTF8Encoding(false, true), Encoding.GetEncoding("GB18030", EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback) })
            {
                try { encoding.GetDecoder().GetCharCount(sample, flush: end); return (encoding, 0, pendingAscii); }
                catch (DecoderFallbackException) { }
            }
            return null;
        }
        public bool CanVerifyAsciiEarly(long charactersRead, long stableOffset) =>
            enableAsciiEarly && previous is null && unmarked && !forcedGb && !asciiPrefixOnly && sampleAllAscii &&
            decoder is AsciiPendingReader { ChosenEncoding: null } && observation is { PrefixBytes: 65536, FileIdentity: not null, ChangeTime: not null } &&
            !ended && !disposed && !interrupted && charactersRead == characters &&
            stableOffset >= 0 && stableOffset <= charactersRead && charactersRead <= 65536;

        public async Task<TextSourceObservation?> VerifyAsciiEarlyAsync(CancellationToken token)
        {
            var sink = new char[8192];
            while (stream.RawBytesHashed < 65536 && !ended && !interrupted)
            {
                token.ThrowIfCancellationRequested();
                if (await reader.ReadAsync(sink.AsMemory(), token).ConfigureAwait(false) == 0) break;
            }
            token.ThrowIfCancellationRequested();
            if (ended || disposed || interrupted || observation is null || stream.ObservedPrefixHash is null ||
                !StringComparer.OrdinalIgnoreCase.Equals(stream.ObservedPrefixHash, observation.PrefixSha256)) return null;
            var identity = stream.Identity;
            if (identity.FileIdentity is null || identity.ChangeTime is null ||
                identity.FileIdentity != observation.FileIdentity || identity.ChangeTime != observation.ChangeTime ||
                SourceStamp.Read(path) != stamp) return null;
            return observation with { Encoding = DeferredTextContract.AsciiOnlyObservation };
        }

        public bool IsUnmarkedText => unmarked && !manualEncoding;
        public string? CompletedEncoding => ended ? decoder is AsciiPendingReader pending ? pending.ChosenEncoding ?? initialEncoding : initialEncoding : null;
        public bool HasUndecodableUnmarkedText => HasCompletedDecoderFailure && IsUnmarkedText && !forcedGb && !unexpectedNul;
        public bool HasCompletedDecoderFailure => ended && decodingFailed && !asciiPrefixOnly && !disposed && hash is not null;
        public bool SourceStayedStable => ended && sourceStayedStable;
        public bool IsStrictGbRetry => forcedGb;
        public bool IsAsciiPrefixOnly => asciiPrefixOnly;
        public async Task<ContentReadSession?> OpenStrictGbRetryAsync(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (!HasUndecodableUnmarkedText || SourceStamp.Read(path) != stamp) return null;
            var identity = stream.Identity;
            return await OpenAsync(owner, path, sourceReads, previous, previous is not null, token, forceGb: true,
                expectedStamp: stamp, expectedIdentity: identity, asciiObservation: asciiObservation, options: options).ConfigureAwait(false);
        }
        public async Task<ContentReadSession?> OpenAsciiPrefixRetryAsync(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (!HasUndecodableUnmarkedText || !sourceStayedStable || SourceStamp.Read(path) != stamp) return null;
            return await OpenAsync(owner, path, sourceReads, null, false, token, expectedStamp: stamp,
                expectedIdentity: stream.Identity, asciiPrefixOnly: true, inheritedObservedSourceChanged: observedSourceChanged,
                options: options).ConfigureAwait(false);
        }
        public override TextReader Reader => reader;
        public override string Provider => "text";
        public override TextLineBreaks LineBreaks => options.LineBreaks;
        public override ReadCoverage Coverage => coverage;
        public override string? Reason => reason;
        public override string? SourceHash => hash;
        public override bool SupportsDeferredText => !ended && !disposed && !interrupted && !cancellationToken.IsCancellationRequested &&
            observation is { Bytes: > 65536, PrefixBytes: >= 65536 } && stream.RawBytesHashed <= observation.Bytes;
        public override TextSourceObservation? CaptureTextSourceObservation()
        {
            if (!SupportsDeferredText) return null;
            return stream.RawBytesHashed >= observation!.PrefixBytes
                ? observation with { PrefixBytes = stream.RawBytesHashed, PrefixSha256 = stream.CurrentHash() }
                : observation;
        }
        public override bool? ObservedSourceChanged => observedSourceChanged;
        public override bool SourceChangedDuringRead => ended && identityChangedDuringRead;
        public override PreviewContentStatus? ContentStatus => contentStatus;
        public override PreviewContentStatus? ContentStatusAt(long offset) =>
            contentStatus == PreviewContentStatus.Available && decodingFailed && offset >= characters
                ? PreviewContentStatus.Unavailable : contentStatus;
        public override string? DescribeOffset(long offset)
        {
            if (previousChunkEndsWithCr && !ended && offset >= characters) return base.DescribeOffset(offset);
            if (lineStarts.Count >= 1_000_000 && offset >= lineStarts[^1]) return base.DescribeOffset(offset);
            var index = lineStarts.BinarySearch(offset); if (index < 0) index = ~index - 1;
            return $"第 {index + 1} 行，字符 {offset - lineStarts[Math.Max(index, 0)] + 1}";
        }
        private void Track(ReadOnlySpan<char> value)
        {
            var start = 0;
            var breaks = LineBreaks;
            if (previousChunkEndsWithCr && !value.IsEmpty)
            {
                if (value[0] == '\n')
                {
                    if (!breaks.IgnoreCarriageReturn) lineStarts[^1] = characters + 1;
                    else if (lineStarts.Count < 1_000_000) lineStarts.Add(characters + 1);
                    start = 1;
                }
                previousChunkEndsWithCr = false;
            }
            while (lineStarts.Count < 1_000_000 && start < value.Length)
            {
                var next = value[start..].IndexOfAny('\r', '\n');
                if (next < 0) break;
                var index = start + next;
                start = index + 1;
                if (value[index] == '\r')
                {
                    if (start < value.Length && value[start] == '\n') start++;
                    else if (start == value.Length) previousChunkEndsWithCr = true;
                }
                if (breaks.IsSeparatorAt(value, index, previousCr: false)) lineStarts.Add(characters + start);
            }
            characters += value.Length;
        }
        private void Finish(bool valid)
        {
            if (ended) return; ended = true; hash = stream.CompleteHash();
            var stable = false;
            try { stable = stamp == SourceStamp.Read(path); }
            catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException) { }
            var endIdentity = observation is null ? null : stream.Identity;
            identityChangedDuringRead = observation is not null && endIdentity is not null && TextIdentityConflicts(observation.FileIdentity,
                observation.ChangeTime, endIdentity.FileIdentity, endIdentity.ChangeTime);
            if (identityChangedDuringRead) stable = false;
            sourceStayedStable = stable;
            coverage = valid && stable && !asciiPrefixOnly ? ReadCoverage.Complete : ReadCoverage.Partial;
            decodingFailed = !valid || asciiPrefixOnly;
            contentStatus = stable && (valid || characters > 0) ? PreviewContentStatus.Available : PreviewContentStatus.Unavailable;
            reason = !stable ? "读取时文件发生变化，请重新检查" : valid && !asciiPrefixOnly ? null :
                unexpectedNul ? "文件包含无法识别的内容，已保留能够读取的部分" :
                manualEncoding ? "文件包含不符合所选编码的内容，已保留能够读取的部分" : "文件文字编码有错误，已保留能够读取的部分";
            if (previous is not null && observation is not null)
                observedSourceChanged = CompareObservedText(previous, observation with { Encoding = CompletedEncoding ?? observation.Encoding },
                    stream.ObservedPrefixHash, stable, sampleAllAscii, endIdentity ?? stream.Identity, asciiObservation);
        }
        private sealed class TrackingReader(TextSession owner, LegacyTextByteLayout byteLayout) : TextReader, ILegacyTextByteLayoutReader, IEncryptedSnapshotEligible, ILegacyTextReplaySource
        {
            public LegacyTextByteLayout LegacyByteLayout => byteLayout;
            public bool AllowEncryptedSnapshot => !owner.asciiPrefixOnly;
            public bool CanReplayLegacyText => !owner.disposed && owner.ended && owner.coverage == ReadCoverage.Complete &&
                owner.sourceStayedStable && !owner.identityChangedDuringRead && !owner.asciiPrefixOnly &&
                owner.hash is { Length: 64 } && owner.CompletedEncoding is not null;

            public async Task<ContentReadSession?> OpenLegacyTextReplayAsync(CancellationToken token)
            {
                token.ThrowIfCancellationRequested();
                if (!CanReplayLegacyText) return null;
                return await OpenAsync(owner.owner, owner.path, owner.sourceReads, null, false, token,
                    forceGb: owner.forcedGb, expectedStamp: owner.stamp, expectedIdentity: owner.stream.Identity,
                    options: owner.options).ConfigureAwait(false);
            }

            public bool ConfirmLegacyTextReplay(ContentReadSession replay) =>
                CanReplayLegacyText && replay is TextSession other && !other.disposed && other.ended &&
                other.coverage == ReadCoverage.Complete && other.sourceStayedStable && !other.identityChangedDuringRead &&
                ReferenceEquals(owner.owner, other.owner) && string.Equals(owner.path, other.path, StringComparison.Ordinal) && owner.stamp == other.stamp &&
                other.reader.LegacyByteLayout == byteLayout && other.LineBreaks == owner.LineBreaks &&
                string.Equals(owner.CompletedEncoding, other.CompletedEncoding, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(owner.hash, other.hash, StringComparison.OrdinalIgnoreCase);

            public override int Read()
            {
                var character = new char[1];
                return Read(character, 0, 1) == 0 ? -1 : character[0];
            }
            public override int Peek()
            {
                if (owner.ended) return -1;
                owner.cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var value = owner.decoder.Peek();
                    if (value == -1) owner.Finish(valid: true);
                    else if (value == 0 && owner.unmarked)
                    {
                        owner.unexpectedNul = true; owner.interrupted = true;
                        var bytes = new byte[65536];
                        while (owner.stream.Read(bytes, 0, bytes.Length) != 0) { }
                        owner.Finish(valid: false); return -1;
                    }
                    return value;
                }
                catch (DecoderFallbackException)
                {
                    owner.interrupted = true;
                    var bytes = new byte[65536];
                    while (owner.stream.Read(bytes, 0, bytes.Length) != 0) { }
                    owner.Finish(valid: false); return -1;
                }
                catch (Exception error) when (error is IOException or OperationCanceledException)
                { owner.interrupted = true; throw; }
            }
            public override async ValueTask<int> ReadAsync(Memory<char> buffer, CancellationToken ct = default)
            {
                if (owner.ended) return 0;
                owner.cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    ct.ThrowIfCancellationRequested();
                    if (buffer.IsEmpty) return 0;
                    var count = await owner.decoder.ReadAsync(buffer, ct).ConfigureAwait(false);
                    var nul = owner.unmarked ? buffer.Span[..count].IndexOf('\0') : -1;
                    if (nul >= 0)
                    {
                        if (nul > 0) owner.Track(buffer.Span[..nul]);
                        owner.unexpectedNul = true; owner.interrupted = true;
                        var bytes = new byte[65536];
                        while (await owner.stream.ReadAsync(bytes, ct).ConfigureAwait(false) != 0) { }
                        owner.Finish(valid: false); return nul;
                    }
                    if (count == 0) owner.Finish(valid: true); else owner.Track(buffer.Span[..count]);
                    return count;
                }
                catch (DecoderFallbackException)
                {
                    owner.interrupted = true;
                    var bytes = new byte[65536];
                    while (await owner.stream.ReadAsync(bytes, ct).ConfigureAwait(false) != 0) { }
                    owner.Finish(valid: false); return 0;
                }
                catch (Exception error) when (error is IOException or OperationCanceledException)
                { owner.interrupted = true; throw; }
            }
            public override int Read(char[] buffer, int index, int count) => ReadAsync(buffer.AsMemory(index, count)).AsTask().GetAwaiter().GetResult();
            public override Task<int> ReadAsync(char[] buffer, int index, int count) => ReadAsync(buffer.AsMemory(index, count)).AsTask();
        }
        public override ValueTask DisposeAsync()
        {
            TaskCompletionSource? start = null;
            Task result;
            lock (disposeGate)
            {
                if (disposeTask is null)
                {
                    disposed = true;
                    start = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    disposeTask = start.Task;
                }
                result = disposeTask;
            }
            if (start is not null) _ = DisposeCoreAsync(start);
            return new ValueTask(result);
        }

        private async Task DisposeCoreAsync(TaskCompletionSource result)
        {
            try
            {
                Exception? decoderFailure = null, hashFailure = null, sourceFailure = null;
                try { decoder.Dispose(); }
                catch (Exception error) { decoderFailure = error; }
                try { await stream.DisposeAsync().ConfigureAwait(false); }
                catch (Exception error) { hashFailure = error; }
                try { await sourceLease.DisposeAsync().ConfigureAwait(false); }
                catch (Exception error) { sourceFailure = error; }

                var first = decoderFailure ?? hashFailure ?? sourceFailure;
                if (first is null) { result.TrySetResult(); return; }
                var second = decoderFailure is not null ? hashFailure ?? sourceFailure : hashFailure is not null ? sourceFailure : null;
                var third = decoderFailure is not null && hashFailure is not null ? sourceFailure : null;
                if (second is not null)
                    ThrowReadCleanupFailure(first, third is null ? second : new AggregateException(second, third), CancellationToken.None);
                ThrowReadCleanupFailure(null, first, CancellationToken.None);
                result.TrySetException(first);
            }
            catch (Exception error) { result.TrySetException(error); }
        }
    }

    private sealed class HashingStream(FileStream inner, ISourceReadLimiter sourceReads, CancellationToken cancellationToken,
        long? observedPrefixBytes = null) : Stream
    {
        private readonly IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        private readonly ObservedPrefixHash? observedPrefix = observedPrefixBytes is { } bytes ? new(bytes) : null;
        private string? completed;
        internal TextHandleIdentity Identity => TextHandleIdentity.Read(inner.SafeFileHandle);
        public long RawBytesHashed { get; private set; }
        public string CurrentHash() => completed ?? Convert.ToHexString(hash.GetCurrentHash());
        public string? ObservedPrefixHash => observedPrefix?.CompletedHash;
        public string CompleteHash() => completed ??= Convert.ToHexString(hash.GetHashAndReset());
        private void Append(ReadOnlySpan<byte> bytes)
        {
            hash.AppendData(bytes);
            observedPrefix?.Append(bytes);
            RawBytesHashed = checked(RawBytesHashed + bytes.Length);
            if (!bytes.IsEmpty) SourceReadWaitContext.ReportProgress();
        }
        public override int Read(byte[] buffer, int offset, int count)
            => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer)
        { var n = sourceReads.Read(inner, buffer, cancellationToken); Append(buffer[..n]); return n; }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var linked = cancellationToken.CanBeCanceled && ct.CanBeCanceled && ct != cancellationToken
                ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, ct) : null;
            var token = linked?.Token ?? (ct.CanBeCanceled ? ct : cancellationToken);
            var n = await sourceReads.ReadAsync(inner, buffer, token).ConfigureAwait(false);
            Append(buffer.Span[..n]); return n;
        }
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct)
            => ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => inner.Length;
        public override long Position { get => inner.Position; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        { if (disposing) { try { hash.Dispose(); } finally { observedPrefix?.Dispose(); } } base.Dispose(disposing); }
        public override ValueTask DisposeAsync()
        { try { hash.Dispose(); } finally { observedPrefix?.Dispose(); } GC.SuppressFinalize(this); return ValueTask.CompletedTask; }
    }
}
