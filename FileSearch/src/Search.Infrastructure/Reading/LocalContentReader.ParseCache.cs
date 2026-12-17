using Search.Contracts;

namespace Search.Infrastructure.Reading;

public sealed partial class LocalContentReader
{
    internal IDocumentParseCache ParseCache { get; init; } = new DocumentParseCache();
    private int parseCacheUnavailable;
    private long documentParserAttempts;
    internal long DocumentParserAttempts => Interlocked.Read(ref documentParserAttempts);

    public void SetDocumentParseCacheEnabled(bool enabled)
    {
        // Configuration invalidates in-flight store generations. It never
        // changes original results or deletes any user file/cache directory.
        try
        {
            ParseCache.Configure(enabled);
            Interlocked.Exchange(ref parseCacheUnavailable, 0);
        }
        catch (Exception error)
        {
            Interlocked.Exchange(ref parseCacheUnavailable, 1);
            CheckReadFailure(error);
            throw new InvalidOperationException("文档解析缓存设置未能应用，本次仍可直接读取。", error);
        }
    }

    public void ClearDocumentParseCache()
    {
        try { ParseCache.Clear(); }
        catch (Exception error)
        {
            Interlocked.Exchange(ref parseCacheUnavailable, 1);
            CheckReadFailure(error);
            throw new InvalidOperationException("文档解析缓存未能清空，直接读取不受此缓存影响。", error);
        }
    }

    private static DocumentParseKey? ParseCacheKey(string sourceHash, string extension, string? sourceDigest, bool rawParts = false)
    {
        // The session supplies the current source manifest identity even when it borrows equivalent files from an older release.
        if (sourceDigest is null) return null;
        try
        {
            var key = new DocumentParseKey(sourceHash, extension.ToLowerInvariant(), sourceDigest,
                DocumentParseEnvironment.Read(), rawParts ? DocumentParseKey.RawTextPartsProfile : DocumentParseKey.ExtractionProfile);
            return key.Valid ? key : null;
        }
        catch (Exception error) { CheckReadFailure(error); return null; }
    }

    private static bool ParseCacheEnvironmentMatches(DocumentParseKey key)
    {
        try { return key.EnvironmentSha256 == DocumentParseEnvironment.Read(); }
        catch (Exception error) { CheckReadFailure(error); return false; }
    }

    private DocumentParseCacheProbe? ReadParseCache(DocumentParseKey? key)
    {
        if (key is null || Volatile.Read(ref parseCacheUnavailable) != 0) return null;
        try
        {
            if (!ParseCache.Status.Enabled) return null;
            var probe = ParseCache.Lookup(key);
            if (probe is null || probe.Generation <= 0 || probe.Value is { } value && !key.Accepts(value))
                throw new InvalidDataException("解析缓存返回了不同的来源身份。");
            return probe.Value is not null && !ParseCacheEnvironmentMatches(key) ? probe with { Value = null } : probe;
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            CheckReadFailure(error);
            Interlocked.Exchange(ref parseCacheUnavailable, 1);
            return null;
        }
    }

    private ParsedDocument? CaptureParseCache(string text, string reason, string hash,
        IReadOnlyList<(long Start, long End, string Label)> positions,
        IReadOnlyList<Search.Application.ContentAlternativeGroup> alternatives, bool groupsConfirmed,
        CancellationToken token, IReadOnlyList<string>? confirmedUnitKinds = null, int unitProofVersion = 0)
    {
        if (Volatile.Read(ref parseCacheUnavailable) != 0) return null;
        try
        {
            return ParsedDocument.Create(text, reason, hash,
                positions.Select(position => new DocumentParseSegment(position.Start, position.End, position.Label)).ToArray(),
                alternatives, groupsConfirmed, token, confirmedUnitKinds, unitProofVersion);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            CheckReadFailure(error);
            Interlocked.Exchange(ref parseCacheUnavailable, 1);
            return null;
        }
    }

    private async Task StoreParseCacheImmediatelyAsync(DocumentParseKey? key, ParsedDocument? value, DocumentParseCacheProbe? probe, CancellationToken token)
    {
        if (key is null || value is null || probe is null || Volatile.Read(ref parseCacheUnavailable) != 0) return;
        try
        {
            token.ThrowIfCancellationRequested();
            if (!ParseCacheEnvironmentMatches(key) || !ParseCache.Store(key, value, probe.Generation)) return;
            if (!probe.FromPersistence && probe.PersistentGeneration > 0 && PersistentParseCache is { } persistent)
                _ = await persistent.StoreAsync(key, value, probe.PersistentGeneration, token).ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            CheckReadFailure(error);
            Interlocked.Exchange(ref parseCacheUnavailable, 1);
        }
    }

    private static BufferedSession FromParseCache(ParsedDocument value, TrackedSourceLease lease, bool allowUnitProof, Search.Engine.TextLineBreaks lineBreaks) =>
        new(value.Text, DocumentProvider, ReadCoverage.Partial, value.Reason, value.SourceHash,
            value.Segments.Select(segment => (segment.Start, segment.End, segment.Label)).ToArray(),
            sourceLease: lease, contentStatus: PreviewContentStatus.Available,
            alternatives: value.Alternatives.Select(group => group with { }).ToArray(),
            alternativeGroupsConfirmed: value.AlternativeGroupsConfirmed,
            confirmedSpreadsheetUnits: allowUnitProof && value.UnitProofVersion == 2 && value.ConfirmedUnitKinds is not null,
            spreadsheetUnitKinds: value.ConfirmedUnitKinds, lineBreaks: lineBreaks);

    private void ClearParseCacheAfterDrained()
    {
        try { ParseCache.Clear(); }
        catch (Exception error)
        {
            CheckReadFailure(error);
            Interlocked.Exchange(ref parseCacheUnavailable, 1);
        }
    }
}
