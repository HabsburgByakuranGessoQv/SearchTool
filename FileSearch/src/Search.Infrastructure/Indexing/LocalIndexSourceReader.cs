using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using Search.Application;
using Search.Application.Indexing;
using Search.Contracts;
using Search.Infrastructure.Reading;
using Search.Infrastructure.Runtime;

namespace Search.Infrastructure.Indexing;

// Ordinary-file bridge. It borrows the existing reader/hasher services and owns
// only each opened read session. Containers require their own parent-bound path.
internal sealed class LocalIndexSourceReader : IIndexSourceReader
{
    private readonly IContentReader reader;
    private readonly IFileHasher hasher;
    private readonly Func<string> identity;
    internal LocalIndexSourceReader(IContentReader reader, IFileHasher hasher, Func<string>? identity = null)
    {
        this.reader = reader ?? throw new ArgumentNullException(nameof(reader));
        this.hasher = hasher ?? throw new ArgumentNullException(nameof(hasher));
        this.identity = identity ?? ReadingIdentity;
    }

    public async Task<IndexSourceEntry> ReadAsync(string entryId, DiscoveredResource source, IndexReadOptions options,
        IndexTextLimits limits, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(source); ArgumentNullException.ThrowIfNull(limits); limits.Validate();
        if (!Enum.IsDefined(options.Text.Encoding) || !Enum.IsDefined(options.Text.LineEndings))
            throw new ArgumentException("索引读取选项无效。");
        BodyIndexDefinitionContract.PathText(source.Path);
        if (!BodyIndexDefinitionContract.Id(entryId) || source.IsDirectory || source.Excluded || source.Size < 0 ||
            source.ArchiveCandidate || source.MailCandidate || source.ArchiveMember is not null || source.MailAttachment is not null ||
            source.ArchiveBatch is not null || source.MailBatch is not null) throw new ArgumentException("普通索引读取来源无效。");
        token.ThrowIfCancellationRequested();
        if (!options.IndexContents) return Fallback(IndexBodyCoverage.NamesOnly, "按设置仅收录文件名，正文未读取。");
        if (source.Error is not null) return Fallback(IndexBodyCoverage.Unavailable, "发现时无法读取这个来源。");
        var beforeIdentity = identity();
        if (!IndexCommitReceipt.Hash(beforeIdentity)) throw new InvalidDataException("索引读取组件身份无效。");
        ContentReadSession? session = null;
        Exception? failure = null;
        IndexTextProjection? projection = null;
        string? hash = null, provider = null;
        var coverage = ReadCoverage.Unreadable;
        var changed = false; var protectedContent = false; var rangesStable = false; var encodingConfirmed = false;
        try
        {
            session = await reader.OpenAsync(source.Path, options.Text, token)
                .ConfigureAwait(false);
            var ranges = session.MatchRanges.ToArray();
            projection = await IndexTextAnalyzer.ReadAsync(session.Reader, ranges, limits, token).ConfigureAwait(false);
            hash = session.SourceHash; provider = session.Provider; coverage = session.Coverage;
            changed = session.SourceChangedDuringRead; protectedContent = session.Protected;
            rangesStable = ranges.SequenceEqual(session.MatchRanges);
            encodingConfirmed = EncodingConfirmed(session);
        }
        catch (Exception error) { failure = error; }
        if (session is not null)
        {
            try { await session.DisposeAsync().ConfigureAwait(false); }
            catch (Exception cleanup)
            {
                // Cleanup failure is never downgraded to an ordinary unavailable
                // source or plain cancellation. The builder must not publish.
                throw new AggregateException("索引读取清理未完成，本代次不能发布。",
                    failure is null ? new[] { cleanup } : new[] { failure, cleanup });
            }
        }
        if (failure is not null)
        {
            RequireOrdinarySourceFailure(failure);
            token.ThrowIfCancellationRequested();
            return Fallback(IndexBodyCoverage.Unavailable, "来源读取失败，正文保留直接查找回退。");
        }
        token.ThrowIfCancellationRequested();
        if (protectedContent) return Fallback(IndexBodyCoverage.Unavailable, "受保护内容未形成可核对的正文索引。");
        if (changed || !rangesStable || !encodingConfirmed || coverage != ReadCoverage.Complete || projection?.State != IndexTextReadState.Complete)
            return Fallback(IndexBodyCoverage.Partial, "来源、读取覆盖或文字预算未完整确认，正文保留直接查找回退。");
        // Only the ordinary text pipeline currently supplies a complete indexed
        // reading identity. Parsed document coverage remains explicit fallback.
        if (provider != "text" || hash is null || !IndexCommitReceipt.Hash(hash))
            return Fallback(IndexBodyCoverage.Partial, "此读取方式尚未确认完整索引身份，正文保留直接查找回退。");
        if (identity() != beforeIdentity)
            return Fallback(IndexBodyCoverage.Partial, "读取环境已变化，正文保留直接查找回退。");
        FileHashRead observed;
        try { observed = await hasher.ReadAsync(source.Path, [FileHashAlgorithm.Sha256], token).ConfigureAwait(false); }
        catch (Exception error)
        {
            RequireOrdinarySourceFailure(error);
            token.ThrowIfCancellationRequested();
            return Fallback(IndexBodyCoverage.Unavailable, "读取后无法核对来源，正文保留直接查找回退。");
        }
        token.ThrowIfCancellationRequested();
        if (observed.Values is not { Length: 1 } || observed.Values[0].Algorithm != FileHashAlgorithm.Sha256 ||
            !IndexCommitReceipt.Hash(observed.Values[0].Value) || observed.Bytes < 0 || observed.Modified == default)
            throw new InvalidDataException("索引来源核对返回了无效身份。");
        if (observed.Values[0].Value != hash || identity() != beforeIdentity)
            return Fallback(IndexBodyCoverage.Partial, "读取后来源或环境已变化，正文保留直接查找回退。");
        return IndexSourceEntry.Create(entryId, source.Path, observed.Bytes, observed.Modified,
            IndexBodyCoverage.Complete, null, true, hash, beforeIdentity, projection);

        IndexSourceEntry Fallback(IndexBodyCoverage state, string notice) => IndexSourceEntry.Create(entryId, source.Path,
            source.Error is null ? source.Size : null, source.Modified == default ? null : source.Modified,
            state, notice, false);
    }

    private static void RequireOrdinarySourceFailure(Exception error)
    {
        var inspected = ReaderFaultPolicy.ScanSessionFault(error);
        if (inspected.Fatal is not null)
        {
            if (!ReferenceEquals(inspected.Fatal, error)) ReaderFaultPolicy.NoteSessionFault(inspected.Fatal, "IndexSourceFailure", error);
            ExceptionDispatchInfo.Capture(inspected.Fatal).Throw();
        }
        if (inspected.Incomplete || error.Data.Contains("ReadCleanupFailure") || error is not (IOException or UnauthorizedAccessException or NotSupportedException or FormatException or TimeoutException))
            ExceptionDispatchInfo.Capture(error).Throw();
    }

    internal static bool EncodingConfirmed(ContentReadSession session) => session is not ITextEncodingRetry retry ||
        !retry.HasCompletedDecoderFailure && !retry.HasUndecodableUnmarkedText && !retry.IsAsciiPrefixOnly && retry.SourceStayedStable;

    internal static string ReadingIdentity()
    {
        // The text reader implementation and extraction environment must match
        // when a future query uses this generation to exclude candidates.
        var value = "FileSearch.TextIndex.v2:" + typeof(LocalContentReader).Module.ModuleVersionId.ToString("N") +
            ":" + DocumentParseEnvironment.Read();
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    }
}
