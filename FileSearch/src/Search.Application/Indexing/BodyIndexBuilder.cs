using Search.Contracts;

namespace Search.Application.Indexing;

// This optional port returns only a source-owned immutable entry after reader
// cleanup and byte/reader identity confirmation. It never commits generations.
internal readonly record struct IndexReadOptions(TextReadOptions Text, bool IndexContents = true);

internal interface IIndexSourceReader
{
    Task<IndexSourceEntry> ReadAsync(string entryId, DiscoveredResource source, IndexReadOptions options,
        IndexTextLimits limits, CancellationToken token);
}

internal sealed record BodyIndexBuildProgress(int Sources, int CompleteBodies, int NameOnly, int Uncovered, long AccountedBytes);
internal sealed record BodyIndexBuildBudget(int MaximumSources = 100000, long MaximumSourceBytes = 64L * 1024 * 1024);

internal sealed class BodyIndexBuilder
{
    private readonly IFileDiscovery discovery;
    private readonly IIndexSourceReader? reader;
    private readonly IIndexContainerSourceReader? containers;
    internal BodyIndexBuilder(IFileDiscovery discovery, IIndexSourceReader? reader, IIndexContainerSourceReader? containers = null)
    { this.discovery = discovery ?? throw new ArgumentNullException(nameof(discovery)); this.reader = reader; this.containers = containers; }

    internal async Task<BodyIndexGeneration> BuildAsync(BodyIndexDefinition original, string generationId,
        CancellationToken token, Action<BodyIndexBuildProgress>? progress = null,
        BodyIndexBuildBudget? budget = null, IndexTextLimits? textLimits = null)
    {
        var definition = BodyIndexDefinitionContract.Copy(original);
        if (!BodyIndexDefinitionContract.Id(generationId)) throw new ArgumentException("索引代次标识无效。");
        budget ??= new(); textLimits ??= new(); textLimits.Validate();
        if (budget.MaximumSources is < 1 or > 100000 || budget.MaximumSourceBytes is < 1 or > 64L * 1024 * 1024)
            throw new ArgumentException("索引构建预算无效。");
        // Reject a requested missing capability before discovering any sources.
        if (definition.Scope.SearchArchives && (containers?.SupportsArchives != true ||
                (definition.Scope.SearchMailAttachments ? discovery is not IMailFileDiscovery : discovery is not IArchiveFileDiscovery)) ||
            definition.Scope.SearchMailAttachments && (containers?.SupportsMail != true || discovery is not IMailFileDiscovery))
            throw new NotSupportedException("索引容器发现或读取组件不可用，不能用普通文件冒充完整范围。");
        if (definition.Scope.IndexContents && reader is null)
            throw new NotSupportedException("正文索引读取组件不可用，原普通查找不受影响。");
        var options = new IndexReadOptions(new(definition.Scope.TextEncoding, definition.Scope.TextLineEndings, definition.Scope.ReadUnknownAsText));
        var request = new ScanRequest
        {
            Roots = definition.Scope.Roots.ToArray(), ExcludedRoots = definition.Scope.ExcludedRoots.ToArray(),
            Extensions = definition.Scope.Extensions.ToArray(), IncludeSubfolders = definition.Scope.IncludeSubfolders,
            Target = SearchTarget.Files, SearchArchives = definition.Scope.SearchArchives,
            ExpandCompoundTar = definition.Scope.ExpandCompoundTar,
            SearchMailAttachments = definition.Scope.SearchMailAttachments, TextEncoding = definition.Scope.TextEncoding,
            TextLineEndings = definition.Scope.TextLineEndings, ReadUnknownAsText = definition.Scope.ReadUnknownAsText
        };
        token.ThrowIfCancellationRequested();
        var rows = new List<IndexSourceEntry>();
        var keys = new HashSet<string>(StringComparer.Ordinal);
        long bytes = 0; var complete = 0; var names = 0; var uncovered = 0;
        var discovered = definition.Scope.SearchMailAttachments
            ? ((IMailFileDiscovery)discovery).EnumerateWithMailAsync(request, token)
            : definition.Scope.SearchArchives ? ((IArchiveFileDiscovery)discovery).EnumerateWithArchivesAsync(request, token)
            : discovery.EnumerateAsync(request, token);
        await foreach (var source in discovered.WithCancellation(token).ConfigureAwait(false))
        {
            token.ThrowIfCancellationRequested();
            if (source is null) throw new InvalidDataException("索引发现返回了空来源。");
            if (source.Excluded) continue;
            if (source.Error is not null)
                throw new IOException("索引范围发现不完整，原代次保留；请处理无法访问的位置后重试。");
            if (source.IsDirectory) continue;
            if (source.ArchiveCandidate || source.MailCandidate)
            {
                if (containers is null || source.ArchiveCandidate && !definition.Scope.SearchArchives ||
                    source.MailCandidate && !definition.Scope.SearchMailAttachments)
                    throw new InvalidDataException("发现了未请求的索引容器来源。");
                if (rows.Count >= budget.MaximumSources || bytes >= budget.MaximumSourceBytes)
                    throw new IOException("索引来源达到上限，未读取或保存截断范围。");
                var members = await containers.ReadAsync(source, definition, textLimits,
                    new(budget.MaximumSources - rows.Count, budget.MaximumSourceBytes - bytes), token).ConfigureAwait(false);
                if (members is null) throw new InvalidDataException("索引容器结果为空。");
                foreach (var member in members)
                {
                    token.ThrowIfCancellationRequested();
                    if (member is null || member.Path != source.Path || source.ArchiveCandidate != (member.Archive is not null) ||
                        source.MailCandidate != (member.Attachment is not null)) throw new InvalidDataException("索引容器结果来源不一致。");
                    if (member.Archive is { } archive && archive.Route !=
                        (definition.Scope.ExpandCompoundTar && ArchiveMemberContract.IsCompoundTarPath(source.Path)
                            ? ArchiveMemberRoute.ExpandedCompoundTar : (ArchiveMemberRoute?)null))
                        throw new InvalidDataException("索引压缩包读取方式与范围不一致。");
                    Add(member);
                }
                continue;
            }
            if (source.ArchiveMember is not null ||
                source.MailAttachment is not null || source.ArchiveBatch is not null || source.MailBatch is not null ||
                source.Size < 0) throw new InvalidDataException("普通索引发现返回了不受支持的来源。");
            BodyIndexDefinitionContract.PathText(source.Path);
            if (rows.Count >= budget.MaximumSources) throw new IOException("索引来源数达到上限，未发布截断代次。");
            var id = Guid.NewGuid().ToString("N");
            var row = definition.Scope.IndexContents
                ? await reader!.ReadAsync(id, source, options, textLimits, token).ConfigureAwait(false)
                : IndexSourceEntry.Create(id, source.Path, source.Size, KnownDate(source.Modified),
                    IndexBodyCoverage.NamesOnly, "按设置仅收录文件名，正文未读取。", false);
            if (row.EntryId != id || row.Path != source.Path || row.Archive is not null || row.Attachment is not null)
                throw new InvalidDataException("索引读取结果与所请求来源不一致。");
            Add(row);
        }
        token.ThrowIfCancellationRequested();
        var sources = IndexSourceCatalog.Create(rows, token, budget.MaximumSources, budget.MaximumSourceBytes);
        return new(definition.Id, generationId, BodyIndexDefinitionContract.Fingerprint(definition.Scope),
            DateTimeOffset.UtcNow, sources, token: token);

        void Add(IndexSourceEntry row)
        {
            var charge = checked(row.AccountedBytes + (row.Body?.AccountedBytes ?? 0));
            if (!keys.Add(row.SourceKey)) throw new InvalidDataException("索引发现返回了重复来源。");
            if (rows.Count >= budget.MaximumSources || charge > budget.MaximumSourceBytes - bytes) throw new IOException("索引来源容量达到上限，未发布截断代次。");
            rows.Add(row); bytes += charge;
            if (row.Coverage == IndexBodyCoverage.Complete) complete++;
            else if (row.Coverage == IndexBodyCoverage.NamesOnly) names++;
            else uncovered++;
            progress?.Invoke(new(rows.Count, complete, names, uncovered, bytes));
        }
    }

    private static DateTimeOffset? KnownDate(DateTimeOffset value) => value == default ? null : value.ToUniversalTime();
}
