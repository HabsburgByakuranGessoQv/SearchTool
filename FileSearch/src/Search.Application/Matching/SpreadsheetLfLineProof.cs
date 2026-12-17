using Search.Contracts;
using Search.Engine;

namespace Search.Application;

// A deliberately narrow proof for complete cell representations separated by LF.
// It never upgrades workbook coverage or accepts formula/comment fragments.
internal sealed class SpreadsheetLfLineProof
{
    private readonly ContentReadSession session;
    private readonly IConfirmedSpreadsheetUnits units;
    private readonly TextReader reader;
    private readonly string content, hash;
    private readonly TextLineBreaks breaks;
    private readonly ContentRange[] ranges;
    private readonly ContentAlternativeGroup[] groups;
    private readonly string[] kinds;
    private int revoked;

    private SpreadsheetLfLineProof(ContentReadSession session, IConfirmedSpreadsheetUnits units,
        TextReader reader, string content, string hash, TextLineBreaks breaks, ContentRange[] ranges,
        ContentAlternativeGroup[] groups, string[] kinds)
    {
        this.session = session; this.units = units; this.reader = reader; this.content = content; this.hash = hash; this.breaks = breaks;
        this.ranges = ranges; this.groups = groups; this.kinds = kinds;
    }

    internal static SpreadsheetLfLineProof? TryCreate(ContentReadSession session, TextLineBreaks breaks,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(session); token.ThrowIfCancellationRequested();
        if (breaks != session.LineBreaks || breaks.IgnoreLineFeed || session is not IConfirmedSpreadsheetUnits { HasConfirmedEmittedUnits: true } units ||
            session.Reader is not IImmutableContentReader { ImmutableContent: { } content } ||
            session.Provider != "document:segments-v1" || session.Coverage != ReadCoverage.Partial ||
            !session.HasCompleteExtractedSnapshot || !session.AlternativeGroupsConfirmed || session.Protected ||
            session.SourceChangedDuringRead || session.ContentStatus != PreviewContentStatus.Available ||
            session.SourceHash is not { Length: 64 } hash || !hash.All(char.IsAsciiHexDigit)) return null;
        var reader = session.Reader;
        var sourceRanges = session.MatchRanges; var sourceGroups = session.AlternativeGroups; var sourceKinds = units.ConfirmedUnitKinds;
        if (sourceRanges is null || sourceGroups is null || sourceKinds is null) return null;
        var ranges = sourceRanges.ToArray(); var kinds = sourceKinds.ToArray();
        if (ranges.Length == 0 || ranges.Length > 10000 || ranges.Length != kinds.Length) return null;
        if (ranges.Any(range => range is null)) return null;
        ContentAlternativeGroup[] groups;
        try { groups = ContentAlternativeGroup.Freeze(sourceGroups, ranges, token); }
        catch (InvalidDataException) { return null; }
        var cursor = 0;
        for (var i = 0; i < ranges.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var range = ranges[i];
            if (range is null || kinds[i] is not ("cell" or "cachedValue") || range.Offset != cursor ||
                range.Length <= 0 || range.Length >= content.Length - cursor) return null;
            var slice = content.AsSpan(cursor, range.Length);
            // A trailing LF plus the synthetic separator could manufacture an
            // empty line; a trailing CR could combine with it into a false CRLF.
            if (slice[^1] is '\r' or '\n' || content[cursor + range.Length] != '\n') return null;
            cursor += range.Length + 1;
        }
        if (cursor != content.Length) return null;
        var proof = new SpreadsheetLfLineProof(session, units, reader, content, hash, breaks, ranges, groups, kinds);
        return proof.Revision() is null ? null : proof;
    }

    // The session owns the source lease and frozen ranges. Once a check fails,
    // this proof cannot be reactivated, even if a provider later reverts its state.
    internal long? Revision()
    {
        if (Volatile.Read(ref revoked) != 0) return null;
        if (!units.HasConfirmedEmittedUnits || !session.HasCompleteExtractedSnapshot ||
            !session.AlternativeGroupsConfirmed || session.Protected || session.SourceChangedDuringRead ||
            session.Coverage != ReadCoverage.Partial || session.ContentStatus != PreviewContentStatus.Available || session.LineBreaks != breaks ||
            !ReferenceEquals(reader, session.Reader) || reader is not IImmutableContentReader immutable ||
            !ReferenceEquals(content, immutable.ImmutableContent) ||
            !string.Equals(hash, session.SourceHash, StringComparison.OrdinalIgnoreCase) ||
            session.MatchRanges is not { } currentRanges || session.AlternativeGroups is not { } currentGroups ||
            units.ConfirmedUnitKinds is not { } currentKinds ||
            !currentRanges.SequenceEqual(ranges) || !currentGroups.SequenceEqual(groups) ||
            !currentKinds.SequenceEqual(kinds))
        { Interlocked.Exchange(ref revoked, 1); return null; }
        return 1;
    }
}
