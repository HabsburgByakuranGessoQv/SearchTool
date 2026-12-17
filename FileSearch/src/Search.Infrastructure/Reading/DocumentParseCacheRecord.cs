using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Search.Application;

namespace Search.Infrastructure.Reading;

// Module-private, bounded payload. This plaintext codec is never a disk format:
// callers must use DocumentParseCacheProtection before any persistent write.
internal sealed record StoredDocumentParse(DocumentParseKey Key, DateTimeOffset Created, DateTimeOffset Expires, ParsedDocument Value);

internal static class DocumentParseCacheRecord
{
    internal const int MaximumBytes = (int)ParsedDocument.MaximumBytes + 4096;
    internal static readonly TimeSpan MaximumLifetime = TimeSpan.FromDays(7);
    private static ReadOnlySpan<byte> Magic => "FSPARC02"u8;
    private static readonly UnicodeEncoding Utf16 = new(false, false, true);

    internal static byte[] Encode(DocumentParseKey key, ParsedDocument value, DateTimeOffset created, DateTimeOffset expires,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(key); ArgumentNullException.ThrowIfNull(value);
        if (!key.Accepts(value)) throw Invalid();
        ValidateTimes(created.UtcTicks, expires.UtcTicks);
        using var output = new MemoryStream();
        try
        {
            output.Write(Magic); Long(created.UtcTicks); Long(expires.UtcTicks);
            Text(key.SourceSha256); Text(key.Extension); Text(key.AssetSha256); Text(key.EnvironmentSha256); Number(key.Profile);
            Text(value.Text); Text(value.Reason);
            Number(value.Segments.Count);
            foreach (var segment in value.Segments)
            { token.ThrowIfCancellationRequested(); Long(segment.Start); Long(segment.End); Text(segment.Label); }
            Number(value.Alternatives.Count);
            foreach (var group in value.Alternatives)
            { token.ThrowIfCancellationRequested(); Number(group.RawRangeIndex); Number(group.DisplayRangeIndex); }
            Number(value.AlternativeGroupsConfirmed ? 1 : 0);
            token.ThrowIfCancellationRequested();
            return output.ToArray();
        }
        finally
        {
            // MemoryStream.ToArray detaches the returned payload; clear the
            // expandable work buffer even if encoding failed or was canceled.
            CryptographicOperations.ZeroMemory(output.GetBuffer().AsSpan());
        }

        void Room(int count)
        { token.ThrowIfCancellationRequested(); if (count < 0 || count > MaximumBytes - output.Length) throw Invalid(); }
        void Number(int value)
        { Room(4); Span<byte> bytes = stackalloc byte[4]; BinaryPrimitives.WriteInt32LittleEndian(bytes, value); output.Write(bytes); }
        void Long(long value)
        { Room(8); Span<byte> bytes = stackalloc byte[8]; BinaryPrimitives.WriteInt64LittleEndian(bytes, value); output.Write(bytes); }
        void Text(string value)
        {
            var length = Utf16.GetByteCount(value); Room(checked(4 + length)); Number(length);
            var bytes = Utf16.GetBytes(value);
            try { output.Write(bytes); } finally { CryptographicOperations.ZeroMemory(bytes); }
        }
    }

    internal static ParsedDocument? Decode(ReadOnlySpan<byte> payload, DocumentParseKey expected, DateTimeOffset now,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(expected);
        token.ThrowIfCancellationRequested();
        if (!expected.Valid || payload.Length is < 8 or > MaximumBytes) throw Invalid();
        var input = new Input(payload);
        if (!input.Take(8).SequenceEqual(Magic)) throw Invalid();
        var created = input.Long(); var expires = input.Long();
        ValidateTimes(created, expires);
        var actual = new DocumentParseKey(input.Text(64), input.Text(16), input.Text(64), input.Text(64), input.Number());
        if (!actual.Valid) throw Invalid();
        // A valid but stale/foreign record is not an answer to the current key.
        // The authenticated wrapper has already verified its complete ciphertext.
        if (actual != expected || now.UtcTicks < created || now.UtcTicks >= expires) return null;
        token.ThrowIfCancellationRequested();
        var text = input.Text(1_010_000); var reason = input.Text(4096);
        var segmentCount = input.Number();
        if (segmentCount is < 0 or > 10000) throw Invalid();
        var segments = new DocumentParseSegment[segmentCount];
        long charge = 256L + 2L * (text.Length + reason.Length + actual.SourceSha256.Length) + 128L * segmentCount;
        for (var index = 0; index < segments.Length; index++)
        {
            token.ThrowIfCancellationRequested();
            var start = input.Long(); var end = input.Long(); var label = input.Text(32768);
            charge += 2L * label.Length;
            if (charge > ParsedDocument.MaximumBytes) throw Invalid();
            segments[index] = new(start, end, label);
        }
        var groupCount = input.Number();
        if (groupCount < 0 || groupCount > segmentCount / 2 || charge + 64L * groupCount > ParsedDocument.MaximumBytes) throw Invalid();
        var groups = new ContentAlternativeGroup[groupCount];
        for (var index = 0; index < groups.Length; index++)
        { token.ThrowIfCancellationRequested(); groups[index] = new(input.Number(), input.Number()); }
        var confirmed = input.Number();
        if (confirmed is not (0 or 1) || !input.End) throw Invalid();
        var result = ParsedDocument.Create(text, reason, actual.SourceSha256, segments, groups, confirmed == 1, token) ?? throw Invalid();
        return actual.Accepts(result) ? result : throw Invalid();
    }

    internal static StoredDocumentParse Inspect(ReadOnlySpan<byte> payload, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (payload.Length is < 8 or > MaximumBytes) throw Invalid();
        var input = new Input(payload);
        if (!input.Take(8).SequenceEqual(Magic)) throw Invalid();
        var created = input.Long(); var expires = input.Long();
        ValidateTimes(created, expires);
        var key = new DocumentParseKey(input.Text(64), input.Text(16), input.Text(64), input.Text(64), input.Number());
        if (!key.Valid) throw Invalid();
        var start = new DateTimeOffset(created, TimeSpan.Zero);
        // Validate the complete body even for an expired record before maintenance.
        var value = Decode(payload, key, start, token) ?? throw Invalid();
        return new(key, start, new DateTimeOffset(expires, TimeSpan.Zero), value);
    }

    private static void ValidateTimes(long created, long expires)
    {
        if (created < DateTime.MinValue.Ticks || expires > DateTime.MaxValue.Ticks || expires <= created ||
            expires - created > MaximumLifetime.Ticks) throw Invalid();
    }
    private static InvalidDataException Invalid() => new("文档解析缓存记录无效。");

    private ref struct Input(ReadOnlySpan<byte> bytes)
    {
        private ReadOnlySpan<byte> remaining = bytes;
        internal bool End => remaining.IsEmpty;
        internal ReadOnlySpan<byte> Take(int count)
        {
            if (count < 0 || count > remaining.Length) throw Invalid();
            var value = remaining[..count]; remaining = remaining[count..]; return value;
        }
        internal int Number() => BinaryPrimitives.ReadInt32LittleEndian(Take(4));
        internal long Long() => BinaryPrimitives.ReadInt64LittleEndian(Take(8));
        internal string Text(int maximumCharacters)
        {
            var count = Number();
            if (count < 0 || count % 2 != 0 || count > 2 * maximumCharacters) throw Invalid();
            try { return Utf16.GetString(Take(count)); }
            catch (DecoderFallbackException) { throw Invalid(); }
        }
    }
}

