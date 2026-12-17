using System.Collections.ObjectModel;
using Search.Contracts;

namespace Search.Application.Indexing;

internal enum IndexSourceFreshness { Current, Changed, Unavailable, Uncovered }
internal interface IIndexSourceVerifier
{
    Task<IndexSourceFreshness> VerifyAsync(IndexSourceEntry source, CancellationToken token);
}

// Accepted only from a top-level ordinary body condition that is necessary for
// the request. Other semantics remain with the existing final matcher.
internal sealed class BodyIndexLiteralQuery
{
    private readonly ScanRequest request;
    private BodyIndexLiteralQuery(ScanRequest request)
    { this.request = request; Words = Array.AsReadOnly(request.Content!.Words.ToArray()); RequireAll = request.Content.RequireAll; }
    internal ReadOnlyCollection<string> Words { get; }
    internal bool RequireAll { get; }

    internal static BodyIndexLiteralQuery? FromRequest(ScanRequest request, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        // Existing generations contain extracted text, never raw package markup.
        // Direct reading remains available; do not use an old zero proof for this mode.
        if (request.CompressedDocumentMode != CompressedDocumentReadMode.ExtractedText) return null;
        // A body-index proof cannot describe source text with a converter disabled.
        if (DocumentReaderSelection.Copy(request.DocumentReaders) is not null) return null;
        if (request.FilterReaders is not null) return null;
        if (request.ConverterReaders is not null) return null;
        var condition = request.Content;
        if (request.ResultScope is not null || request.Target != SearchTarget.Files || request.SelectedRules is null ||
            request.SelectedRules.Length != 0 || request.RequireContentAndAnyRule || condition is null ||
            condition.Type != ConditionType.Words || condition.Words is not { Length: >= 1 and <= 32 } ||
            condition.Children is not { Length: 0 } || condition.IncludeFileName || condition.IncludeFolderPath ||
            condition.LegacyRows is not null || condition.WordList is not null || condition.WordListSource is not null ||
            condition.FileHash is not null || condition.FuzzyText is not null || condition.VisualPattern is not null ||
            condition.BodyLines is not null || condition.BodyLineByLine || condition.MaximumGap is not null ||
            condition.SeparateNearTerms || condition.LegacyLineLength is not null || condition.LineRange is not null)
            return null;
        var words = condition.Words.ToArray();
        long characters = 0;
        foreach (var word in words)
        {
            if (string.IsNullOrEmpty(word) || word.Length > 1024 || !PreviewLayoutContract.WellFormed(word)) return null;
            characters += word.Length;
            if (characters > 8192) return null;
        }
        return new(RequestSnapshot.Create(request, token).Request);
    }
    internal bool Covers(BodyIndexDefinition definition)
    {
        var requested = new BodyIndexScope
        {
            Roots = request.Roots, ExcludedRoots = request.ExcludedRoots, Extensions = request.Extensions,
            IncludeSubfolders = request.IncludeSubfolders, SearchArchives = request.SearchArchives,
            ExpandCompoundTar = request.ExpandCompoundTar,
            SearchMailAttachments = request.SearchMailAttachments, TextEncoding = request.TextEncoding,
            TextLineEndings = request.TextLineEndings, ReadUnknownAsText = request.ReadUnknownAsText,
            IncludeFileNames = definition.Scope.IncludeFileNames, IndexContents = definition.Scope.IndexContents
        };
        // Requests may exceed the index's independent path or extension budget.
        // Such a scope cannot be proven identical to a valid stored definition.
        string requestedFingerprint;
        try { requestedFingerprint = BodyIndexDefinitionContract.Fingerprint(requested); }
        catch (ArgumentException) { return false; }
        return requestedFingerprint == BodyIndexDefinitionContract.Fingerprint(definition.Scope);
    }

    // A per-source zero proof need not have identical discovery roots: current
    // discovery already chose this exact source. Only options that change the
    // extracted text must agree, and every proof still verifies current bytes.
    internal bool CompatibleReading(BodyIndexDefinition definition) =>
        definition.Scope.IndexContents && definition.Scope.TextEncoding == request.TextEncoding &&
        definition.Scope.TextLineEndings == request.TextLineEndings &&
        definition.Scope.ReadUnknownAsText == request.ReadUnknownAsText;

    // Preserve the original name/date/size/attribute filters in current discovery.
    // The copy given to the service cannot mutate this query's frozen intent.
    internal ScanRequest DiscoveryRequest(CancellationToken token) => RequestSnapshot.Create(request, token).Request;
}

internal sealed record BodyIndexQueryPlan(ReadOnlyCollection<DiscoveredResource> Candidates, int Discovered,
    int Pruned, int Unverified, bool UsedProjection);

// Enumerates the CURRENT scope, including newly created files. Persisted paths
// alone can never define the current result universe. Output is a candidate plan,
// not results or proof that any candidate matches.
internal sealed class BodyIndexQueryPlanner
{
    private readonly IFileDiscovery discovery;
    private readonly IIndexSourceVerifier verifier;
    internal BodyIndexQueryPlanner(IFileDiscovery discovery, IIndexSourceVerifier verifier)
    { this.discovery = discovery ?? throw new ArgumentNullException(nameof(discovery)); this.verifier = verifier ?? throw new ArgumentNullException(nameof(verifier)); }

    internal async Task<BodyIndexQueryPlan> PlanAsync(BodyIndexDefinition original, BodyIndexGeneration generation,
        BodyIndexLiteralQuery query, CancellationToken token, int maximumSources = 100000, long maximumBytes = 64L * 1024 * 1024)
    {
        var definition = BodyIndexDefinitionContract.Copy(original);
        ArgumentNullException.ThrowIfNull(generation); ArgumentNullException.ThrowIfNull(query);
        if (maximumSources is < 1 or > 100000 || maximumBytes is < 1 or > 64L * 1024 * 1024) throw new ArgumentException("索引查询预算无效。");
        if (!query.Covers(definition) || generation.IndexId != definition.Id || generation.DefinitionHash != BodyIndexDefinitionContract.Fingerprint(definition.Scope))
            throw new InvalidOperationException("索引范围或读取方式已变化，请更新索引或直接查找。");
        if (definition.Scope.SearchArchives || definition.Scope.SearchMailAttachments ||
            generation.Sources.Entries.Any(row => row.Archive is not null || row.Attachment is not null))
            throw new NotSupportedException("容器索引查询桥尚未接入，请使用普通查找。");
        token.ThrowIfCancellationRequested();
        var selection = generation.Candidates.SelectMask(query.Words, query.RequireAll, token);
        var catalog = generation.Sources;
        var request = query.DiscoveryRequest(token);
        var candidates = new List<DiscoveredResource>(); var seen = new HashSet<string>(StringComparer.Ordinal);
        var discovered = 0; var pruned = 0; var unverified = 0; long bytes = 0;
        await foreach (var source in discovery.EnumerateAsync(request, token).WithCancellation(token).ConfigureAwait(false))
        {
            token.ThrowIfCancellationRequested();
            if (source is null) throw new InvalidDataException("索引查询发现返回了空来源。");
            if (source.Excluded) continue;
            if (source.Error is not null) throw new IOException("当前范围发现不完整，不能用旧索引冒充完整查询。");
            if (source.IsDirectory) continue;
            BodyIndexDefinitionContract.PathText(source.Path);
            if (source.ArchiveCandidate || source.MailCandidate || source.ArchiveMember is not null ||
                source.MailAttachment is not null || source.ArchiveBatch is not null || source.MailBatch is not null ||
                source.Size < 0 || !seen.Add(source.Path)) throw new InvalidDataException("索引查询来源无法确认或重复。");
            var charge = 512L + source.Path.Length * 2L;
            if (++discovered > maximumSources || charge > maximumBytes - bytes) throw new IOException("索引查询来源超过本次预算，未返回截断集合。");
            bytes += charge;
            if (definition.Scope.IndexContents && selection.UsesProjection &&
                catalog.TryFindOrdinal((false, source.Path), out var ordinal) && !selection.Contains(ordinal))
            {
                var prior = catalog.Entries[ordinal];
                var freshness = await verifier.VerifyAsync(prior, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (!Enum.IsDefined(freshness)) throw new InvalidDataException("索引来源核对返回了未知状态。");
                if (freshness == IndexSourceFreshness.Current) { pruned++; continue; }
                unverified++;
            }
            candidates.Add(source);
        }
        token.ThrowIfCancellationRequested();
        return new(Array.AsReadOnly(candidates.ToArray()), discovered, pruned, unverified,
            definition.Scope.IndexContents && selection.UsesProjection);
    }
}
