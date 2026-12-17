using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using Search.Application;
using Search.Application.Indexing;
using Search.Contracts;
using Search.Infrastructure.Runtime;

namespace Search.Infrastructure.Indexing;

// Frozen per ordinary request, weakly owned. Current discovery defines the
// result universe; selected indexes only supply independently verified proofs.
internal sealed class BodyIndexScanAcceleration : IIndexScanAcceleration
{
    private readonly Func<BodyIndexScanSnapshot[]> selected;
    private readonly IIndexSourceVerifier verifier;
    private readonly Func<bool> enabled;
    private readonly Func<string, string, bool> stillSelected;
    private readonly ConditionalWeakTable<ScanRequest, Lazy<Prepared>> prepared = new();
    private string? lastProblem;
    internal string? LastProblem => Volatile.Read(ref lastProblem);

    internal BodyIndexScanAcceleration(Func<BodyIndexScanSnapshot?> selected, IIndexSourceVerifier verifier, Func<bool>? enabled = null)
    {
        ArgumentNullException.ThrowIfNull(selected);
        this.selected = () => selected() is { } snapshot ? [snapshot] : [];
        this.verifier = verifier ?? throw new ArgumentNullException(nameof(verifier));
        this.enabled = enabled ?? (() => true); stillSelected = (_, _) => true;
    }
    private BodyIndexScanAcceleration(Func<BodyIndexScanSnapshot[]> selected, IIndexSourceVerifier verifier,
        Func<bool> enabled, Func<string, string, bool> stillSelected)
    {
        this.selected = selected ?? throw new ArgumentNullException(nameof(selected));
        this.verifier = verifier ?? throw new ArgumentNullException(nameof(verifier));
        this.enabled = enabled ?? throw new ArgumentNullException(nameof(enabled));
        this.stillSelected = stillSelected ?? throw new ArgumentNullException(nameof(stillSelected));
    }
    internal static BodyIndexScanAcceleration ForSelection(Func<BodyIndexScanSnapshot[]> selected, IIndexSourceVerifier verifier,
        Func<bool> enabled, Func<string, string, bool> stillSelected) => new(selected, verifier, enabled, stillSelected);

    public async Task<IndexNonMatchProof?> TryExcludeAsync(ScanRequest request, DiscoveredResource source, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(request); ArgumentNullException.ThrowIfNull(source); token.ThrowIfCancellationRequested();
        // Ordinary index proof does not establish link identity, scope or current permission.
        if (request.LinkedScan is not null) return null;
        if (source.IsDirectory || source.Excluded || source.Error is not null || source.ArchiveCandidate || source.MailCandidate ||
            source.ArchiveBatch is not null || source.MailBatch is not null) return null;
        try
        {
            if (!enabled()) return null;
            var plan = prepared.GetValue(request, value => new Lazy<Prepared>(() => Prepare(value, token),
                LazyThreadSafetyMode.ExecutionAndPublication)).Value;
            if (plan.Candidates.Length == 0) return null;
            var lookup = IndexSourceEntry.LookupFor(source);
            // Most sources have one candidate at most. Allocate the
            // deduplication set only when a second distinct proof is tried.
            (string Hash, string Reader, long Bytes)? firstChecked = null;
            HashSet<(string Hash, string Reader, long Bytes)>? checkedFacts = null;
            foreach (var candidate in plan.Candidates)
            {
                token.ThrowIfCancellationRequested();
                if (!candidate.Sources.TryFindOrdinal(lookup, out var ordinal) || candidate.Mask.Contains(ordinal)) continue;
                var entry = candidate.Sources.Entries[ordinal];
                if (entry.Coverage != IndexBodyCoverage.Complete || !entry.SourceConfirmed ||
                    entry.SourceHash is null || entry.ReaderIdentity is null || entry.Size is null ||
                    entry.Size != source.Size || !enabled() || !stillSelected(candidate.IndexId, candidate.GenerationId)) continue;
                var facts = (entry.SourceHash, entry.ReaderIdentity, entry.Size.Value);
                if (firstChecked is { } first)
                {
                    if (facts == first || !(checkedFacts ??= new()).Add(facts)) continue;
                }
                else firstChecked = facts;
                var freshness = await verifier.VerifyAsync(entry, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (!Enum.IsDefined(freshness)) throw new InvalidDataException("索引来源核对状态无效。");
                if (enabled() && stillSelected(candidate.IndexId, candidate.GenerationId) && freshness == IndexSourceFreshness.Current)
                    return new(source.Path, entry.Size.Value, entry.SourceHash!, entry.Archive, entry.Attachment);
            }
            return null;
        }
        catch (Exception error) when (error is IOException or ArgumentException or InvalidOperationException or NotSupportedException)
        {
            var failure = ReaderFaultPolicy.ScanSessionFault(error);
            if (failure.Fatal is not null)
            {
                if (!ReferenceEquals(error, failure.Fatal)) ReaderFaultPolicy.NoteSessionFault(failure.Fatal, "IndexAccelerationFailure", error);
                ExceptionDispatchInfo.Capture(failure.Fatal).Throw();
            }
            if (failure.Incomplete || error.Data.Contains("ReadCleanupFailure")) throw;
            token.ThrowIfCancellationRequested();
            Volatile.Write(ref lastProblem, "索引加速暂不可用，当前文件已回到直接读取。");
            _ = prepared.GetValue(request, _ => new Lazy<Prepared>(() => Prepared.Empty));
            return null;
        }
    }

    private Prepared Prepare(ScanRequest request, CancellationToken token)
    {
        if (request.IsRuleTrial) return Prepared.Empty;
        var query = BodyIndexLiteralQuery.FromRequest(request, token);
        if (query is null || query.RequireAll && query.Words.Count > 1) return Prepared.Empty;
        var snapshots = selected();
        if (snapshots.Length == 0) return Prepared.Empty;
        var group = BodyIndexSelection.Create(snapshots);
        var candidates = new List<Candidate>(group.Snapshots.Count);
        foreach (var snapshot in group.Snapshots.OrderByDescending(item => item.Generation.CreatedUtc))
        {
            token.ThrowIfCancellationRequested();
            if (!query.CompatibleReading(snapshot.Definition)) continue;
            var generation = snapshot.Generation;
            var selection = generation.Candidates.SelectMask(query.Words, query.RequireAll, token);
            if (!selection.UsesProjection) continue;
            // The mask and source ordinals originate from this same immutable
            // generation. Do not retain the postings or construct a per-query
            // dictionary of every absent document.
            candidates.Add(new(snapshot.Definition.Id, generation.GenerationId, generation.Sources, selection));
        }
        token.ThrowIfCancellationRequested();
        return new(candidates.ToArray());
    }
    private sealed record Candidate(string IndexId, string GenerationId, IndexSourceCatalog Sources, IndexCandidateMask Mask);
    private sealed record Prepared(Candidate[] Candidates)
    {
        internal static readonly Prepared Empty = new([]);
    }
}
