using Search.Application;
using Search.Contracts;

namespace Search.Infrastructure.Reading;

public sealed partial class LocalContentReader : IArchiveContentReader
{
    async Task<ArchiveContentInventory> IArchiveContentReader.InspectArchiveAsync(string path, int maximumEntries,
        long maximumArchiveBytes, CancellationToken cancellationToken)
        => await InspectArchiveAsync(path, maximumEntries, maximumArchiveBytes, null, cancellationToken).ConfigureAwait(false);

    async Task<ArchiveContentInventory> IArchiveContentReader.InspectArchiveForMemberAsync(string path, int maximumEntries,
        long maximumArchiveBytes, ArchiveMemberRoute? route, CancellationToken cancellationToken)
        => await InspectArchiveAsync(path, maximumEntries, maximumArchiveBytes, route, cancellationToken).ConfigureAwait(false);

    private async Task<ArchiveContentInventory> InspectArchiveAsync(string path, int maximumEntries,
        long maximumArchiveBytes, ArchiveMemberRoute? route, CancellationToken cancellationToken)
    {
        var inventory = await ListArchiveAsync(path, maximumEntries, maximumArchiveBytes, cancellationToken, route).ConfigureAwait(false);
        return new(inventory.ContainerPath, inventory.SourceHash,
            inventory.Listing.Entries.Select(entry => new ArchiveEntryInfo(entry.Index, entry.Name, entry.Size,
                entry.CompressedSize, entry.Directory, entry.Link, entry.Encrypted, entry.NameUncertain)
            { ModifiedUtc = entry.ModifiedUtc, CreatedUtc = entry.CreatedUtc, AccessedUtc = entry.AccessedUtc,
                DosAttributes = entry.DosAttributes }).ToArray(),
            inventory.Listing.Partial) { Route = inventory.Route };
    }

    async Task<PreviewResponse> IArchiveContentReader.PreviewArchiveMemberAsync(ResultItem item, PreviewRequest request,
        TextReadOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(request);
        if (!Enum.IsDefined(options.Encoding) || !Enum.IsDefined(options.LineEndings)) throw new ArgumentOutOfRangeException(nameof(options));
        PreviewLayoutContract.Validate(request);
        if (request.Offset < 0 || request.Characters is < 1 or > 65536) throw new ArgumentOutOfRangeException(nameof(request));
        ValidateExpectedIdentity(request.ExpectedSourceHash, request.ExpectedProvider);
        if (request.ExpectedLayoutHash is not null || item.ArchiveMember is null ||
            request.JobId != item.JobId || request.ItemId != item.Id ||
            request.Sequence is { } sequence && sequence != item.Sequence)
            throw new ArgumentException("压缩包成员预览信息无效。");
        var member = ArchiveMemberContract.Copy(item.ArchiveMember);
        if (item.IsDirectory || item.Size != member.UncompressedSize || item.Id != ArchiveMemberContract.ResultId(member) ||
            !string.Equals(item.Path, member.ContainerPath, StringComparison.Ordinal))
            throw new ArgumentException("压缩包成员信息不一致，请重新扫描。");
        const long maximumArchiveBytes = 4L * 1024 * 1024 * 1024;
        const long maximumMemberBytes = 1024L * 1024 * 1024;
        var results = await WithArchiveMembersAsync([member], maximumArchiveBytes, maximumMemberBytes, maximumMemberBytes,
            async (current, stream, token) =>
            {
                if (stream is not FileStream file) throw new InvalidDataException("压缩包成员读取结果无效。");
                var stamp = SourceStamp.Read(file.Name);
                var proxy = item with { ArchiveMember = null, Path = file.Name, Size = current.UncompressedSize,
                    Modified = new DateTimeOffset(stamp.Modified, TimeSpan.Zero) };
                var observation = new PreviewObservation { Before = stamp };
                var session = await OpenCoreAsync(file.Name, null, prepareObservation: false, token, options: options,
                    extensionOverride: VirtualEntryExtension(current.EntryName)).ConfigureAwait(false);
                var response = await WithAsyncDisposableAsync(session, token, () =>
                    PreviewCoreAsync(proxy, request, token, observation, stagedSession: session, options: options)).ConfigureAwait(false);
                return DocumentRecord.IsDocument(item.Provider) &&
                    !(request.BindContentIdentity && response.ContentStatus == PreviewContentStatus.Unavailable)
                    ? response with { Locations = item.Locations.Take(200).ToArray() } : response;
            }, cancellationToken).ConfigureAwait(false);
        var result = results.Single();
        if (result.Failure is null) return result.Value ?? throw new InvalidDataException("压缩包预览结果无效。");
        var reason = result.Failure switch
        {
            "ContentLimitReached" => "压缩包内文件过大，本次未预览。",
            "UnsupportedMember" => "压缩包内文件暂不支持读取。",
            "CorruptMember" => "压缩包内文件已损坏，无法预览。",
            _ => "压缩包内文件读取失败，请稍后重试。"
        };
        return new("", request.Offset, false, false, reason, []) { ContentStatus = PreviewContentStatus.Unavailable };
    }

    async Task<PreviewFindResponse> IArchiveContentReader.FindArchiveMemberAsync(ResultItem item, PreviewFindRequest request,
        ScanRequest frozen, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(frozen);
        ValidateFindRequest(request);
        PreviewFindLayoutContract.Validate(request);
        if (item.ArchiveMember is null || request.JobId != item.JobId || request.ItemId != item.Id || request.Sequence != item.Sequence)
            throw new ArgumentException("压缩包成员查找信息无效。");
        var member = ArchiveMemberContract.Copy(item.ArchiveMember);
        if (item.IsDirectory || item.Size != member.UncompressedSize || item.Id != ArchiveMemberContract.ResultId(member) ||
            !string.Equals(item.Path, member.ContainerPath, StringComparison.Ordinal))
            throw new ArgumentException("压缩包成员信息不一致，请重新扫描。");
        var options = ResultContentReadOptions.From(frozen, item);
        var identity = request.RequireLayout
            ? new LayoutDigestIdentity(request.JobId, request.ItemId, request.Sequence, frozen) { CurrentSource = request.CurrentSource }
            : null;
        const long maximumArchiveBytes = 4L * 1024 * 1024 * 1024;
        const long maximumMemberBytes = 1024L * 1024 * 1024;
        var results = await WithArchiveMembersAsync([member], maximumArchiveBytes, maximumMemberBytes, maximumMemberBytes,
            async (current, stream, token) =>
            {
                if (stream is not FileStream file) throw new InvalidDataException("压缩包成员读取结果无效。");
                var stamp = SourceStamp.Read(file.Name);
                var proxy = item with { ArchiveMember = null, Path = file.Name, Size = current.UncompressedSize,
                    Modified = new DateTimeOffset(stamp.Modified, TimeSpan.Zero) };
                return await FindCoreAsync(proxy, request, identity, options, token,
                    () => OpenCoreAsync(file.Name, null, prepareObservation: false, token, options: options,
                        extensionOverride: VirtualEntryExtension(current.EntryName))).ConfigureAwait(false);
            }, cancellationToken).ConfigureAwait(false);
        var result = results.Single();
        if (result.Failure is null)
        {
            var response = result.Value ?? throw new InvalidDataException("压缩包查找结果无效。");
            PreviewFindLayoutContract.Validate(response, request);
            return response;
        }
        return new(null, false, false, ReadCoverage.Unreadable, "压缩包内文件无法读取，请检查后重试。", null, null);
    }

    async Task<ArchiveMemberOutcome<T>[]> IArchiveContentReader.ReadArchiveMemberContentAsync<T>(
        IReadOnlyList<ArchiveMemberReference> members, long maximumArchiveBytes, long maximumMemberBytes,
        long maximumTotalBytes, TextReadOptions options, Func<ArchiveMemberReference, ContentReadSession, CancellationToken, Task<T>> consume,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(consume);
        if (!Enum.IsDefined(options.Encoding) || !Enum.IsDefined(options.LineEndings)) throw new ArgumentOutOfRangeException(nameof(options));
        return await ((IArchiveContentReader)this).ReadArchiveMembersAsync(members, maximumArchiveBytes, maximumMemberBytes,
            maximumTotalBytes, async (member, stream, token) =>
            {
                if (stream is not FileStream file) throw new InvalidDataException("压缩包成员读取结果无效。");
                var extension = VirtualEntryExtension(member.EntryName);
                var session = await OpenCoreAsync(file.Name, null, prepareObservation: false, token, options: options,
                    extensionOverride: extension).ConfigureAwait(false);
                return await WithAsyncDisposableAsync(session, token, () => consume(member, session, token)).ConfigureAwait(false);
            }, cancellationToken).ConfigureAwait(false);
    }

    // Member names only select a reader; they never become paths in the staging directory.
    private static string VirtualEntryExtension(string name)
    {
        var slash = Math.Max(name.LastIndexOf('/'), name.LastIndexOf('\\'));
        var dot = name.LastIndexOf('.');
        var extension = dot > slash ? name[dot..] : "";
        return IsDocumentExtension(extension) || TextExtensions.Contains(extension) ? extension : ".unsupported";
    }

    async Task<ArchiveMemberOutcome<T>[]> IArchiveContentReader.ReadArchiveMembersAsync<T>(
        IReadOnlyList<ArchiveMemberReference> members, long maximumArchiveBytes, long maximumMemberBytes,
        long maximumTotalBytes, Func<ArchiveMemberReference, Stream, CancellationToken, Task<T>> consume,
        CancellationToken cancellationToken)
    {
        var results = await WithArchiveMembersAsync(members, maximumArchiveBytes, maximumMemberBytes,
            maximumTotalBytes, consume, cancellationToken).ConfigureAwait(false);
        return results.Select(item => new ArchiveMemberOutcome<T>(item.Member, item.Value, item.Failure switch
        {
            null => null,
            "UnsupportedMember" => ArchiveMemberFailure.Unsupported,
            "ContentLimitReached" => ArchiveMemberFailure.LimitReached,
            "CorruptMember" => ArchiveMemberFailure.Corrupt,
            "ArchiveReadFailed" => ArchiveMemberFailure.ReadFailed,
            _ => throw new InvalidDataException("压缩包成员读取状态无效。")
        })).ToArray();
    }
}
