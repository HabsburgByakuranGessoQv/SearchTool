using Search.Application;
using Search.Contracts;
using Search.Engine;
using Search.Infrastructure.Files;
using static Search.Infrastructure.Runtime.ReaderFaultPolicy;

namespace Search.Infrastructure.Reading;

public sealed partial class LocalContentReader
{
    public bool SupportsSnapshotFind => true;
    public Task<PreviewFindResponse> FindInSnapshotAsync(ContentReadSession session, PreviewFindRequest request,
        LayoutDigestIdentity identity, CancellationToken cancellationToken)
    {
        if (request.CurrentSource || identity.CurrentSource) throw new ArgumentException("当前内容不能使用扫描快照。");
        // A snapshot must not silently reopen a live path; an unconfirmed session stays unavailable.
        return FindInSessionAsync(session, request, cancellationToken, identity);
    }

    public Task<PreviewFindResponse> FindAsync(ResultItem item, PreviewFindRequest request, CancellationToken cancellationToken) =>
        FindAsync(item, request, default, cancellationToken);

    public async Task<PreviewFindResponse> FindAsync(ResultItem item, PreviewFindRequest request, TextReadOptions options, CancellationToken cancellationToken)
    {
        if (request.RequireLayout) throw new ArgumentException("查找信息缺少读取布局。");
        options = ResultContentReadOptions.Select(options, item);
        var response = await FindCoreAsync(item, request, null, options, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return response;
    }

    public async Task<PreviewFindResponse> FindWithLayoutAsync(ResultItem item, PreviewFindRequest request,
        LayoutDigestIdentity identity, CancellationToken cancellationToken)
    {
        PreviewFindLayoutContract.Validate(request);
        if (!request.RequireLayout || identity.CurrentSource != request.CurrentSource || identity.JobId != request.JobId || identity.ItemId != request.ItemId ||
            identity.Sequence != request.Sequence || identity.RuleId is not null)
            throw new ArgumentException("查找信息无效，请重新查看。");
        var response = await FindCoreAsync(item, request, identity, ResultContentReadOptions.From(identity.Frozen, item), cancellationToken).ConfigureAwait(false);
        PreviewFindLayoutContract.Validate(response, request);
        cancellationToken.ThrowIfCancellationRequested();
        return response;
    }

    private async Task<PreviewFindResponse> FindCoreAsync(ResultItem item, PreviewFindRequest request, LayoutDigestIdentity? identity,
        TextReadOptions options, CancellationToken token, Func<Task<ContentReadSession>>? openStagedSession = null)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArchiveMemberContract.RequireOrdinaryResult(item);
        ValidateFindRequest(request);
        token.ThrowIfCancellationRequested();
        if (item.Coverage == ReadCoverage.Excluded)
            return Unavailable(ReadCoverage.Excluded, item.Reason ?? "此文件已排除，本次未读取。");
        SourceStamp? before = null;
        PreviewFindResponse? observedChange = null;
        PreviewFindResponse Remember(PreviewFindResponse response)
        {
            if (response.SourceChanged || response.LayoutChanged && observedChange is null) observedChange = response;
            return response;
        }
        try
        {
            var path = LocalSourcePathPolicy.ValidateEnumerated(item.Path);
            var initial = SourceStamp.Read(path);
            before = initial;
            var session = openStagedSession is null ? await OpenAsync(path, options, token).ConfigureAwait(false) :
                await openStagedSession().ConfigureAwait(false);
            return await WithReadSessionAsync(session, token, async () =>
            {
                if (session.SourceChangedDuringRead)
                    return Remember(Changed(session.Coverage, "读取时文件发生变化，请重新查找。"));
                if (session is BufferedSession { ScratchUnavailable: true })
                {
                    var state = ObserveScratchSource(item, token, initial);
                    if (state == ScratchSourceState.Missing) return Remember(Changed(session.Coverage, "文件已不存在，无法继续查找。"));
                    if (state == ScratchSourceState.ChangedDuring || !request.CurrentSource && state == ScratchSourceState.Changed) return Remember(Changed(session.Coverage, "文件已变化，请重新检查后查找。"));
                    return Unavailable(session.Coverage, state == ScratchSourceState.Unavailable
                        ? "无法确认文件状态，读取组件暂不可用。" : "读取组件暂不可用，文件内容无法确认。");
                }
                if (session.Protected || session.Coverage is ReadCoverage.Unreadable or ReadCoverage.NotScanned or ReadCoverage.Excluded)
                {
                    if (!session.Protected && session.Coverage == ReadCoverage.Unreadable)
                    {
                        var source = ObserveScratchSource(item, token, initial);
                        if (source == ScratchSourceState.Missing) return Remember(Changed(ReadCoverage.NotScanned, "文件已不存在，无法继续查找。"));
                        if (source == ScratchSourceState.ChangedDuring) return Remember(Changed(session.Coverage, "读取时文件发生变化，请重新查找。"));
                        if (!request.CurrentSource && source == ScratchSourceState.Changed) return Remember(Changed(session.Coverage, "文件已变化，请重新检查后查找。"));
                    }
                    return Unavailable(session.Protected ? ReadCoverage.Unreadable : session.Coverage, session.Reason ?? "这个文件暂时无法查找文字。");
                }
                if (!request.CurrentSource && (initial.Length != item.Size || initial.Modified != item.Modified.UtcDateTime))
                    return Remember(Changed(session.Coverage, "文件已变化，请重新检查后查找。"));
                var result = Remember(await FindWithEncodingRetryAsync(session, request, token, identity, Remember).ConfigureAwait(false));
                var after = SourceStamp.Read(path);
                if (initial != after)
                    return Remember(Changed(session.Coverage, "读取时文件发生变化，请重新查找。"));
                if (!request.CurrentSource && session.SourceHash is { } hash && item.SourceHash is { } savedHash &&
                    !StringComparer.OrdinalIgnoreCase.Equals(hash, savedHash))
                    return Remember(Changed(session.Coverage, "文件已变化，请重新检查后查找。"));
                if (!request.CurrentSource && session.SourceHash is not null && item.SourceHash is not null &&
                    item.Provider is { } previous && !DocumentRecord.CurrentFindProviderMatches(previous, session.Provider))
                    return Remember(Changed(session.Coverage, "读取方式已调整，请重新检查后查找。"));
                return observedChange ?? result;
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException error) { CheckReadFailure(error); throw; }
        catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException)
        {
            CheckReadFailure(error);
            token.ThrowIfCancellationRequested();
            if (observedChange is not null) return observedChange;
            var state = ObserveScratchSource(item, token, before);
            if (state == ScratchSourceState.Missing) return Changed(ReadCoverage.NotScanned, "文件已不存在，无法继续查找。");
            if (state == ScratchSourceState.ChangedDuring || !request.CurrentSource && state == ScratchSourceState.Changed)
                return Changed(ReadCoverage.Unreadable, "文件已变化，请重新检查后查找。");
            return Unavailable(ReadCoverage.Unreadable, state == ScratchSourceState.Unavailable
                ? "无法确认文件状态，请重新检查文件位置和权限。" : "读取组件暂不可用，文件内容无法确认。");
        }
    }

    // Do not expose the first pass after an unmarked decoding failure.
    private static async Task<PreviewFindResponse> FindWithEncodingRetryAsync(ContentReadSession session,
        PreviewFindRequest request, CancellationToken token, LayoutDigestIdentity? identity, Func<PreviewFindResponse, PreviewFindResponse> remember)
    {
        var first = remember(await FindInSessionAsync(session, request, token, identity).ConfigureAwait(false));
        if (session is not ITextEncodingRetry { HasUndecodableUnmarkedText: true } failed) return first;
        token.ThrowIfCancellationRequested();
        if (!failed.SourceStayedStable || !ValidHash(session.SourceHash))
            return Unavailable(request.RequireLayout ? ReadCoverage.Unreadable : ReadCoverage.Partial, "读取时文件内容无法确认，请重新查找。");
        var firstHash = session.SourceHash!;
        var retry = await failed.OpenStrictGbRetryAsync(token).ConfigureAwait(false);
        if (retry is null) return Unavailable(request.RequireLayout ? ReadCoverage.Unreadable : ReadCoverage.Partial, "读取时文件内容无法确认，请重新查找。");
        return await WithReadSessionAsync(retry, token, async () =>
        {
            var result = remember(await FindInSessionAsync(retry, request, token, identity).ConfigureAwait(false));
            token.ThrowIfCancellationRequested();
            if (retry.SourceHash is { } retryHash && !StringComparer.OrdinalIgnoreCase.Equals(firstHash, retryHash))
                return remember(Changed(ReadCoverage.Partial, "读取时文件内容已变化，请重新查找。"));
            if (TextRetryGuard.MayReadAsciiPrefix(session, retry))
            {
                var prefix = await failed.OpenAsciiPrefixRetryAsync(token).ConfigureAwait(false);
                if (prefix is null) return Unavailable(request.RequireLayout ? ReadCoverage.Unreadable : ReadCoverage.Partial, "读取时文件内容无法确认，请重新查找。");
                return await WithReadSessionAsync(prefix, token, async () =>
                {
                    var prefixResult = remember(await FindInSessionAsync(prefix, request, token, identity).ConfigureAwait(false));
                    token.ThrowIfCancellationRequested();
                    if (prefix.SourceHash is { } prefixHash && !StringComparer.OrdinalIgnoreCase.Equals(firstHash, prefixHash))
                        return remember(Changed(ReadCoverage.Partial, "读取时文件内容已变化，请重新查找。"));
                    if (!TextRetryGuard.ConfirmAsciiPrefix(session, prefix))
                        return Unavailable(request.RequireLayout ? ReadCoverage.Unreadable : ReadCoverage.Partial, "文件文字内容无法确认，请重新查找。");
                    return prefixResult;
                }).ConfigureAwait(false);
            }
            if (retry is not ITextEncodingRetry { SourceStayedStable: true } || retry.Coverage != ReadCoverage.Complete ||
                !ValidHash(retry.SourceHash) || !StringComparer.Ordinal.Equals(session.Provider, retry.Provider))
                return Unavailable(request.RequireLayout ? ReadCoverage.Unreadable : ReadCoverage.Partial, "文件文字内容无法确认，请重新查找。");
            return result;
        }).ConfigureAwait(false);
    }

    private static async Task<T> WithReadSessionAsync<T>(ContentReadSession session, CancellationToken token, Func<Task<T>> action)
        => await WithAsyncDisposableAsync(session, token, action).ConfigureAwait(false);

    private static async Task<T> WithAsyncDisposableAsync<T>(IAsyncDisposable resource, CancellationToken token, Func<Task<T>> action)
    {
        Exception? operationFailure = null;
        try { return await action().ConfigureAwait(false); }
        catch (Exception error) { operationFailure = error; throw; }
        finally
        {
            try { await resource.DisposeAsync().ConfigureAwait(false); }
            catch (Exception cleanup)
            {
                ThrowReadCleanupFailure(operationFailure, cleanup, token);
                throw;
            }
        }
    }

    private static async Task<T> WithDisposableAsync<T>(IDisposable resource, CancellationToken token, Func<Task<T>> action)
    {
        Exception? operationFailure = null;
        try { return await action().ConfigureAwait(false); }
        catch (Exception error) { operationFailure = error; throw; }
        finally
        {
            try { resource.Dispose(); }
            catch (Exception cleanup) { ThrowReadCleanupFailure(operationFailure, cleanup, token); throw; }
        }
    }

    // The caller owns the session. Keep only the first, last and requested position, never a hit list.
    internal static async Task<PreviewFindResponse> FindInSessionAsync(ContentReadSession session, PreviewFindRequest request, CancellationToken token,
        LayoutDigestIdentity? identity = null)
    {
        ValidateFindRequest(request);
        token.ThrowIfCancellationRequested();
        if (session.SourceChangedDuringRead) return Changed(session.Coverage, "读取时文件发生变化，请重新查找。");
        if (session.Protected || session.Coverage is ReadCoverage.Unreadable or ReadCoverage.NotScanned or ReadCoverage.Excluded)
            return Unavailable(session.Protected ? ReadCoverage.Unreadable : session.Coverage, session.Reason ?? "这个文件暂时无法查找文字。");
        long? first = null, last = null, selected = null;
        IReadOnlyList<ContentRange> ranges = session.MatchRanges.ToArray();
        using var layoutReader = identity is null ? null : new NavigationLayoutReader(session.Reader);
        var matcher = CompiledCondition.Compile(new Condition(ConditionKind.Words, [request.Text]), request.MatchCase);
        await matcher.EvaluateAsync((TextReader?)layoutReader ?? session.Reader, maxEvidence: 0, cancellationToken: token,
            completionProvider: () => session.Coverage == ReadCoverage.Complete, occurrenceAllowed: Allowed).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (session.SourceChangedDuringRead) return Changed(session.Coverage, "读取时文件发生变化，请重新查找。");
        if (session is ITextEncodingRetry { HasUndecodableUnmarkedText: true })
            return Unavailable(request.RequireLayout ? ReadCoverage.Unreadable : ReadCoverage.Partial, "当前内容暂时无法确认，请重新检查。");
        if (session.Protected)
            return Unavailable(ReadCoverage.Unreadable, "受保护文件暂不提供文字查找。");
        if (request.CurrentSource && session.ContentStatus != PreviewContentStatus.Available)
            return Unavailable(ReadCoverage.Unreadable, "暂时无法确认当前内容，请稍后重试。");
        if (!ValidHash(session.SourceHash))
            return Unavailable(request.RequireLayout ? ReadCoverage.Unreadable : ReadCoverage.Partial, "未能完整核对这个文件，请重新查找。");
        if (request.ExpectedSourceHash is not null && !IdentityMatches(request.ExpectedSourceHash, request.ExpectedProvider!, session))
            return Changed(session.Coverage, "文件内容或读取方式已变化，请重新查找。");
        var layout = identity is null ? null : layoutReader!.Finish(session, ranges, identity, token);
        if (request.ExpectedLayoutHash is { } expected && !string.Equals(expected, layout, StringComparison.OrdinalIgnoreCase))
            return new(null, false, false, session.Coverage, "读取内容已变化，将从头查找。", null, null, null, true);
        bool wrapped = selected is null && first is not null;
        selected ??= request.Backward ? last : first;
        var hit = selected is { } offset ? new PreviewFindHit(offset, request.Text.Length, BoundedFindLocation(session.DescribeOffset(offset))) : null;
        string? reason = hit is null
            ? session.Coverage == ReadCoverage.Complete ? "未找到这个词语。" : "已读取的内容中未找到，其余部分尚不能确认。"
            : session.Coverage == ReadCoverage.Complete ? null : session.Reason ?? "位置仅限已读取的内容。";
        return new(hit, wrapped, false, session.Coverage, reason, session.SourceHash, session.Provider, layout);

        bool Allowed(long offset, int length)
        {
            if (ranges.Count != 0)
            {
                var low = 0; var high = ranges.Count - 1;
                while (low <= high)
                {
                    var middle = low + (high - low) / 2;
                    if (ranges[middle].Offset <= offset) low = middle + 1; else high = middle - 1;
                }
                if (high < 0 || offset - ranges[high].Offset > ranges[high].Length - length) return false;
            }
            first ??= offset; last = offset;
            if (request.Backward ? offset < request.StartOffset : selected is null && offset >= request.StartOffset)
                selected = offset;
            return true;
        }
    }

    private static void ValidateFindRequest(PreviewFindRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Sequence <= 0 || request.StartOffset < 0 || request.Text is null || request.Text.Length is < 1 or > 4096 ||
            !PreviewLayoutContract.WellFormed(request.Text))
            throw new ArgumentException("请输入有效的查找文字。");
        ValidateExpectedIdentity(request.ExpectedSourceHash, request.ExpectedProvider);
    }

    private static void ValidateExpectedIdentity(string? hash, string? provider)
    {
        if (hash is null ? provider is not null : !ValidHash(hash) || string.IsNullOrWhiteSpace(provider) || provider.Length > 128)
            throw new ArgumentException("文件查找信息无效，请重新查找。");
    }

    private static bool ValidHash(string? hash) => hash is { Length: 64 } && hash.All(Uri.IsHexDigit);
    private static string? BoundedFindLocation(string? location)
    {
        if (location is not { Length: > 1024 }) return location;
        var length = 1023;
        if (char.IsHighSurrogate(location[length - 1]) && char.IsLowSurrogate(location[length])) length--;
        return location[..length] + "…";
    }
    private static bool IdentityMatches(string hash, string provider, ContentReadSession session) =>
        StringComparer.OrdinalIgnoreCase.Equals(hash, session.SourceHash) && StringComparer.Ordinal.Equals(provider, session.Provider);
    private static PreviewFindResponse Unavailable(ReadCoverage coverage, string reason) => new(null, false, false, coverage, reason, null, null);
    private static PreviewFindResponse Changed(ReadCoverage coverage, string reason) => new(null, false, true, coverage, reason, null, null);
}
