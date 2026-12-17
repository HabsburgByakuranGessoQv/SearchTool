using System.Collections.ObjectModel;
using Search.Application;
using Search.Contracts;

namespace Search.Infrastructure.Reading;

internal sealed record DocumentParseKey(string SourceSha256, string Extension, string AssetSha256, string EnvironmentSha256, int Profile = 1)
{
    internal const int ExtractionProfile = 1;
    internal const int RawTextPartsProfile = 2;
    internal bool Valid => (Profile == ExtractionProfile || Profile == RawTextPartsProfile && Extension is not null && RawDocumentReadProtocol.Supports(Extension)) && Hash(SourceSha256) && Hash(AssetSha256) && Hash(EnvironmentSha256) &&
        Extension is { Length: > 1 and <= 16 } && Extension[0] == '.' &&
        Extension.Skip(1).All(character => character is >= 'a' and <= 'z' or >= '0' and <= '9');
    internal bool Accepts(ParsedDocument value) => Valid && value.SourceHash == SourceSha256 &&
        (Profile != RawTextPartsProfile || RawDocumentReadProtocol.Cacheable(value)) &&
        (value.ConfirmedUnitKinds is null && value.UnitProofVersion == 0 || value.UnitProofVersion == 2 && Profile == ExtractionProfile &&
            SpreadsheetExtractedUnitProtocol.SpreadsheetExtension(Extension) &&
            value.ConfirmedUnitKinds is not null &&
            value.ConfirmedUnitKinds.All(kind => SpreadsheetExtractedUnitProtocol.ValidKind(kind, Extension)));
    internal static bool Hash(string? value) => value is { Length: 64 } && value.All(character =>
        character is >= '0' and <= '9' or >= 'A' and <= 'F');
}

internal sealed record DocumentParseSegment(long Start, long End, string Label);

// Immutable extraction data only: no file handles, mutable readers, match
// decisions, source paths, task IDs, or claims that unread document parts match.
internal sealed class ParsedDocument
{
    internal const long MaximumBytes = 16L * 1024 * 1024;
    private ParsedDocument(string text, string reason, string sourceHash, DocumentParseSegment[] segments,
        ContentAlternativeGroup[] alternatives, bool groupsConfirmed, long bytes, string[]? confirmedUnitKinds, int unitProofVersion)
    {
        Text = text; Reason = reason; SourceHash = sourceHash;
        Segments = Array.AsReadOnly(segments); Alternatives = Array.AsReadOnly(alternatives);
        AlternativeGroupsConfirmed = groupsConfirmed; AccountedBytes = bytes;
        ConfirmedUnitKinds = confirmedUnitKinds is null ? null : Array.AsReadOnly(confirmedUnitKinds);
        UnitProofVersion = unitProofVersion;
    }

    internal string Text { get; }
    internal string Reason { get; }
    internal string SourceHash { get; }
    internal ReadOnlyCollection<DocumentParseSegment> Segments { get; }
    internal ReadOnlyCollection<ContentAlternativeGroup> Alternatives { get; }
    internal bool AlternativeGroupsConfirmed { get; }
    // Process-local only. The persistent record intentionally does not serialize
    // this provenance, so old and restored records never acquire it implicitly.
    internal ReadOnlyCollection<string>? ConfirmedUnitKinds { get; }
    internal int UnitProofVersion { get; }
    internal long AccountedBytes { get; }

    internal static ParsedDocument? Create(string text, string reason, string sourceHash,
        IReadOnlyList<DocumentParseSegment> segments, IReadOnlyList<ContentAlternativeGroup> alternatives,
        bool groupsConfirmed, CancellationToken token = default, IReadOnlyList<string>? confirmedUnitKinds = null, int unitProofVersion = 0)
    {
        token.ThrowIfCancellationRequested();
        if (text is null || text.Length > 1_010_000 || reason is not { Length: > 0 and <= 4096 } ||
            !DocumentParseKey.Hash(sourceHash) || segments is null || segments.Count > 10000 ||
            alternatives is null || alternatives.Count > segments.Count / 2 ||
            !PreviewLayoutContract.WellFormed(text) || !PreviewLayoutContract.WellFormed(reason)) return null;
        // Snapshot the caller's mutable collections once. Their elements are sealed immutable records.
        var frozenSegments = segments.ToArray();
        var frozenAlternatives = alternatives.ToArray();
        var kinds = confirmedUnitKinds?.ToArray();
        if (kinds is null ? unitProofVersion != 0 : unitProofVersion != 2) return null;
        if (kinds is not null && (!groupsConfirmed || kinds.Length != frozenSegments.Length ||
            kinds.Any(kind => kind is not ("cell" or "formula" or "cachedValue" or "cellComment" or "commentText")))) return null;
        long bytes = 256L + 2L * (text.Length + reason.Length + sourceHash.Length) + 128L * frozenSegments.Length + 64L * frozenAlternatives.Length;
        if (kinds is not null) bytes += kinds.Sum(kind => 32L + 2L * kind.Length);
        long end = 0;
        foreach (var segment in frozenSegments)
        {
            token.ThrowIfCancellationRequested();
            if (segment is null || segment.Start != end || segment.End <= segment.Start || segment.End > text.Length ||
                text[(int)segment.End - 1] != '\n' || segment.Label is not { Length: <= 32768 } ||
                !PreviewLayoutContract.WellFormed(segment.Label)) return null;
            end = segment.End; bytes += 2L * segment.Label.Length;
            if (bytes > MaximumBytes) return null;
        }
        if (end != text.Length) return null;
        var previous = -1;
        foreach (var group in frozenAlternatives)
        {
            token.ThrowIfCancellationRequested();
            if (group is null || group.RawRangeIndex <= previous || group.RawRangeIndex < 0 ||
                group.RawRangeIndex >= frozenSegments.Length - 1 || group.DisplayRangeIndex != group.RawRangeIndex + 1 ||
                frozenSegments[group.RawRangeIndex].End - frozenSegments[group.RawRangeIndex].Start <= 1 ||
                frozenSegments[group.DisplayRangeIndex].End - frozenSegments[group.DisplayRangeIndex].Start <= 1) return null;
            previous = group.DisplayRangeIndex;
        }
        if (bytes > MaximumBytes) return null;
        return new(text, reason, sourceHash, frozenSegments, frozenAlternatives, groupsConfirmed, bytes, kinds, unitProofVersion);
    }
}

internal sealed record DocumentParseCacheProbe(long Generation, ParsedDocument? Value)
{
    internal long PersistentGeneration { get; init; }
    internal bool FromPersistence { get; init; }
}
internal sealed record DocumentParseCacheStatus(bool Enabled, int Entries, long RetainedBytes, long Hits, long Misses)
{
    internal long CapacityBytes { get; init; } = DocumentParseCacheContract.MaximumBytes;
}

internal interface IDocumentParseCache
{
    DocumentParseCacheProbe Lookup(DocumentParseKey key);
    bool Store(DocumentParseKey key, ParsedDocument value, long generation);
    void Configure(bool enabled);
    void Clear();
    DocumentParseCacheStatus Status { get; }
}

// Cross-task, process-local extraction reuse. Fresh full-file hashing and pinned
// reader-version verification are caller preconditions, never inferred here.
internal sealed class DocumentParseCache : IDocumentParseCache
{
    internal const long MaximumCapacity = 64L * 1024 * 1024;
    private sealed class Entry(ParsedDocument value, long bytes)
    {
        internal readonly ParsedDocument Value = value;
        internal readonly long Bytes = bytes;
        internal DateTimeOffset Used;
        internal long Order;
    }
    private readonly object gate = new();
    private readonly Dictionary<DocumentParseKey, Entry> entries = [];
    private readonly long capacity;
    private readonly int maximumEntries;
    private readonly TimeSpan idle;
    private readonly TimeProvider clock;
    // Lower bound on all retained access times. Refreshing an entry can leave the bound earlier than necessary.
    private DateTimeOffset earliestUse = DateTimeOffset.MaxValue;
    private long retainedBytes, hits, misses, generation = 1, order;
    private bool enabled = true;

    internal DocumentParseCache(long capacity = MaximumCapacity, int maximumEntries = 32,
        TimeSpan? idle = null, TimeProvider? clock = null)
    {
        if (capacity is < 1 or > MaximumCapacity || maximumEntries is < 1 or > 32 ||
            idle is { } lifetime && (lifetime <= TimeSpan.Zero || lifetime > TimeSpan.FromMinutes(30)))
            throw new ArgumentOutOfRangeException(nameof(capacity));
        this.capacity = capacity; this.maximumEntries = maximumEntries;
        this.idle = idle ?? TimeSpan.FromMinutes(10); this.clock = clock ?? TimeProvider.System;
    }

    public DocumentParseCacheProbe Lookup(DocumentParseKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        lock (gate)
        {
            var now = clock.GetUtcNow();
            Prune(now);
            if (enabled && key.Valid && entries.TryGetValue(key, out var entry))
            {
                Touch(entry, now); hits++;
                return new(generation, entry.Value);
            }
            misses++; return new(generation, null);
        }
    }

    public bool Store(DocumentParseKey key, ParsedDocument value, long expectedGeneration)
    {
        ArgumentNullException.ThrowIfNull(key); ArgumentNullException.ThrowIfNull(value);
        lock (gate)
        {
            var now = clock.GetUtcNow();
            Prune(now);
            if (!enabled || generation != expectedGeneration || !key.Accepts(value)) return false;
            var bytes = value.AccountedBytes + 512L + 2L * (key.SourceSha256.Length + key.Extension.Length + key.AssetSha256.Length + key.EnvironmentSha256.Length);
            if (bytes > capacity) return false;
            Remove(key);
            while (entries.Count >= maximumEntries || retainedBytes > capacity - bytes)
                Remove(entries.MinBy(pair => pair.Value.Order).Key);
            var entry = new Entry(value, bytes);
            Touch(entry, now);
            entries.Add(key, entry);
            retainedBytes += bytes;
            return true;
        }
    }

    public void Configure(bool value)
    {
        lock (gate) { enabled = value; Reset(); }
    }

    public void Clear() { lock (gate) Reset(); }

    public DocumentParseCacheStatus Status
    {
        get { lock (gate) { Prune(clock.GetUtcNow()); return new(enabled, entries.Count, retainedBytes, hits, misses) { CapacityBytes = capacity }; } }
    }

    private void Reset()
    {
        entries.Clear(); retainedBytes = 0; order = 0; generation++; earliestUse = DateTimeOffset.MaxValue;
    }

    private void Touch(Entry entry, DateTimeOffset now)
    {
        entry.Used = now;
        entry.Order = ++order;
        if (now < earliestUse) earliestUse = now;
    }

    private void Prune(DateTimeOffset now)
    {
        if (now - earliestUse < idle) return;
        earliestUse = DateTimeOffset.MaxValue;
        foreach (var (key, entry) in entries)
        {
            if (now - entry.Used >= idle) Remove(key);
            else if (entry.Used < earliestUse) earliestUse = entry.Used;
        }
    }

    private void Remove(DocumentParseKey key)
    {
        if (entries.Remove(key, out var entry)) retainedBytes -= entry.Bytes;
    }
}
