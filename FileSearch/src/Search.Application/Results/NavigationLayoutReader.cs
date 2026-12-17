using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Search.Contracts;
using Search.Engine;

namespace Search.Application;

// Draft: records exactly the UTF-16 code units consumed by the matcher, independent of read chunking.
// Does not own or close the underlying ContentReadSession.Reader and never writes a full-text copy.
public sealed record LayoutDigestIdentity(string JobId, string ItemId, long Sequence, ScanRequest Frozen, string? RuleId = null)
{
    public bool CurrentSource { get; init; }
    public bool CurrentRules { get; init; }
}

public sealed class NavigationLayoutReader(TextReader inner, Action<ReadOnlyMemory<char>>? observe = null) : TextReader, ILegacyTextByteLayoutReader, IImmutableContentReader, IEncryptedSnapshotEligible, ILegacyTextReplaySource
{
    private readonly IncrementalHash textHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    private long characters;
    private bool ended, finished;
    public string? IntrinsicHash { get; private set; }
    public LegacyTextByteLayout LegacyByteLayout =>
        (inner as ILegacyTextByteLayoutReader)?.LegacyByteLayout ?? LegacyTextByteLayout.None;
    public string? ImmutableContent => (inner as IImmutableContentReader)?.ImmutableContent;
    public bool AllowEncryptedSnapshot => (inner as IEncryptedSnapshotEligible)?.AllowEncryptedSnapshot == true;
    public bool CanReplayLegacyText => (inner as ILegacyTextReplaySource)?.CanReplayLegacyText == true;
    public Task<ContentReadSession?> OpenLegacyTextReplayAsync(CancellationToken token) =>
        inner is ILegacyTextReplaySource source ? source.OpenLegacyTextReplayAsync(token) : Task.FromResult<ContentReadSession?>(null);
    public bool ConfirmLegacyTextReplay(ContentReadSession replay) =>
        inner is ILegacyTextReplaySource source && source.ConfirmLegacyTextReplay(replay);

    public override async ValueTask<int> ReadAsync(Memory<char> buffer, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (finished) throw new InvalidOperationException("读取布局已结束。");
        var read = await inner.ReadAsync(buffer, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (read == 0) { if (!buffer.IsEmpty) ended = true; return 0; }
        AppendUnits(textHash, buffer.Span[..read], token);
        characters = checked(characters + read);
        observe?.Invoke(buffer[..read]);
        return read;
    }

    public override Task<int> ReadAsync(char[] buffer, int index, int count) =>
        ReadAsync(buffer.AsMemory(index, count)).AsTask();

    // Must be called only after the matcher reaches EOF and the reader finalizes source identity.
    internal string Finish(ContentReadSession session, IReadOnlyList<ContentRange> ranges,
        HitNavigationRequest request, ScanRequest frozen, CancellationToken token)
        => Finish(session, ranges, new(request.JobId, request.ItemId, request.Sequence, frozen, request.RuleId) { CurrentRules = request.CurrentRules }, token);

    public string Finish(ContentReadSession session, IReadOnlyList<ContentRange> ranges,
        LayoutDigestIdentity identity, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(identity);
        var intrinsic = FinishIntrinsic(session, ranges, token);
        using var layout = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        layout.AppendData("FileSearch.Layout.Session.v2\0"u8);
        if (identity.CurrentSource) layout.AppendData("FileSearch.Layout.CurrentSource.v1\0"u8);
        if (identity.CurrentRules) layout.AppendData("FileSearch.Layout.CurrentRules.v1\0"u8);
        AppendString(layout, intrinsic, token);
        AppendString(layout, identity.JobId, token);
        AppendString(layout, identity.ItemId, token);
        AppendInt64(layout, identity.Sequence);
        AppendString(layout, identity.RuleId, token);
        var frozenBytes = JsonSerializer.SerializeToUtf8Bytes(identity.Frozen, Protocol.Json);
        if (frozenBytes.Length > Protocol.MaxFrameBytes) throw new InvalidDataException("查找条件过大。");
        layout.AppendData(SHA256.HashData(frozenBytes));
        return Convert.ToHexString(layout.GetHashAndReset());
    }

    public string FinishIntrinsic(ContentReadSession session, IReadOnlyList<ContentRange> ranges, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (session.SourceChangedDuringRead || !ended || finished) throw new InvalidDataException("未能完整记录本次读取布局。");
        finished = true;
        var source = session.SourceHash;
        if (source is not { Length: 64 } || source.Any(ch => !Uri.IsHexDigit(ch)) ||
            session.Provider is not ("text" or "document:segments-v1") ||
            session.Coverage is not (ReadCoverage.Complete or ReadCoverage.Partial))
            throw new InvalidDataException("文件读取身份无法确认。");
        using var layout = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        layout.AppendData("FileSearch.Layout.Intrinsic.v1\0"u8);
        AppendInt64(layout, characters);
        layout.AppendData(textHash.GetHashAndReset());
        AppendString(layout, source.ToUpperInvariant(), token);
        AppendString(layout, session.Provider, token);
        AppendInt64(layout, (int)session.Coverage);
        if (ranges.Count > 10000 || !session.MatchRanges.SequenceEqual(ranges))
            throw new InvalidDataException("读取布局范围已变化。");
        using var structure = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        structure.AppendData("FileSearch.Layout.Structure.v1\0"u8);
        AppendInt64(structure, ranges.Count);
        long previousEnd = 0;
        foreach (var range in ranges)
        {
            token.ThrowIfCancellationRequested();
            if (range.Offset < previousEnd || range.Offset < 0 || range.Length < 0 ||
                range.Offset > characters || range.Length > characters - range.Offset)
                throw new InvalidDataException("读取布局范围无效。");
            AppendInt64(structure, range.Offset);
            AppendInt64(structure, range.Length);
            // For document:segments-v1 the current BufferedSession supplies a constant label per
            // source range. This is an explicit provider assumption requiring independent tests.
            AppendString(structure, session.DescribeOffset(range.Offset), token);
            previousEnd = range.Offset + range.Length;
        }
        if (!session.MatchRanges.SequenceEqual(ranges)) throw new InvalidDataException("读取布局范围已变化。");
        var alternatives = ContentAlternativeGroup.Freeze(session.AlternativeGroups, ranges, token);
        if (alternatives.Length != 0)
        {
            layout.AppendData("FileSearch.Layout.Alternatives.v1\0"u8);
            AppendInt64(layout, alternatives.Length);
            foreach (var group in alternatives)
            {
                token.ThrowIfCancellationRequested();
                AppendInt64(layout, group.RawRangeIndex);
                AppendInt64(layout, group.DisplayRangeIndex);
            }
        }
        if (!session.AlternativeGroups.SequenceEqual(alternatives)) throw new InvalidDataException("文档内容关联已变化。");
        token.ThrowIfCancellationRequested();
        layout.AppendData(structure.GetHashAndReset());
        return IntrinsicHash = Convert.ToHexString(layout.GetHashAndReset());
    }

    private static void AppendInt64(IncrementalHash hash, long value)
    {
        Span<byte> bytes = stackalloc byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(bytes, value);
        hash.AppendData(bytes);
    }

    private static void AppendString(IncrementalHash hash, string? text, CancellationToken token)
    {
        AppendInt64(hash, text?.Length ?? -1);
        if (text is not null) AppendUnits(hash, text.AsSpan(), token);
    }

    private static void AppendUnits(IncrementalHash hash, ReadOnlySpan<char> text, CancellationToken token)
    {
        // Chunk independently of source reads and encode raw code units, including lone surrogates.
        if (BitConverter.IsLittleEndian)
        {
            while (!text.IsEmpty)
            {
                token.ThrowIfCancellationRequested();
                var take = Math.Min(text.Length, 4096);
                hash.AppendData(MemoryMarshal.AsBytes(text[..take]));
                text = text[take..];
            }
            return;
        }
        var rented = ArrayPool<byte>.Shared.Rent(8192);
        try
        {
            while (!text.IsEmpty)
            {
                token.ThrowIfCancellationRequested();
                var take = Math.Min(text.Length, 4096);
                for (var index = 0; index < take; index++)
                    BinaryPrimitives.WriteUInt16LittleEndian(rented.AsSpan(index * 2, 2), text[index]);
                hash.AppendData(rented.AsSpan(0, take * 2));
                text = text[take..];
            }
        }
        finally { ArrayPool<byte>.Shared.Return(rented, clearArray: true); }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) textHash.Dispose();
        base.Dispose(disposing);
    }
}
