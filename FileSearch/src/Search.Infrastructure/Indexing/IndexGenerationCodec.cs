using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Search.Application.Indexing;
using Search.Contracts;

namespace Search.Infrastructure.Indexing;

internal sealed record IndexGenerationPayload(BodyIndexDefinition Definition, BodyIndexGeneration Generation);

// A plaintext codec only. Storage must protect the complete payload before
// writing it and clear its owned plaintext byte array afterward. No I/O here.
internal static class IndexGenerationCodec
{
    internal const int MaximumBytes = 64 * 1024 * 1024;
    private static ReadOnlySpan<byte> Magic => "FSBIDX01"u8;
    private static readonly Encoding Utf16 = new UnicodeEncoding(false, false, true);

    internal static byte[] Encode(BodyIndexDefinition definition, BodyIndexGeneration generation, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var copied = BodyIndexDefinitionContract.Copy(definition);
        if (generation is null || copied.Id != generation.IndexId ||
            BodyIndexDefinitionContract.Fingerprint(copied.Scope) != generation.DefinitionHash ||
            generation.Sources.Entries.Count > 100000 || generation.Sources.AccountedBytes > 64L * 1024 * 1024 ||
            generation.Candidates.TermCount > 250000 || generation.Candidates.AccountedBytes > 128L * 1024 * 1024)
            throw Invalid();
        var json = JsonSerializer.SerializeToUtf8Bytes(copied, Protocol.Json);
        byte[]? result = null;
        try
        {
            if (json.Length > BodyIndexDefinitionContract.MaximumBytes) throw Invalid();
            var sizing = new Output(null);
            Write(sizing);
            token.ThrowIfCancellationRequested();
            // Size first so growth never abandons an uncleared plaintext buffer.
            result = GC.AllocateUninitializedArray<byte>(sizing.Position);
            var output = new Output(result);
            Write(output);
            if (output.Position != result.Length) throw Invalid();
            token.ThrowIfCancellationRequested();
            return result;
        }
        catch
        {
            if (result is not null) CryptographicOperations.ZeroMemory(result);
            throw;
        }
        finally { CryptographicOperations.ZeroMemory(json); }

        void Write(Output output)
        {
            token.ThrowIfCancellationRequested();
            output.Raw(Magic); output.Int32(json.Length); output.Raw(json);
            output.Text(generation.GenerationId, 32); output.Text(generation.DefinitionHash, 64);
            output.Int64(generation.CreatedUtc.UtcTicks); output.Int32(generation.Sources.Entries.Count);
            var postings = 0;
            foreach (var row in generation.Sources.Entries)
            {
                token.ThrowIfCancellationRequested();
                ValidateArchiveRoute(copied.Scope, row.Archive);
                output.Text(row.EntryId, 32); output.Text(row.Path, 32767);
                output.OptionalNumber(row.Size); output.OptionalNumber(row.ModifiedUtc?.UtcTicks);
                output.Byte((byte)row.Coverage); output.Boolean(row.SourceConfirmed);
                output.OptionalText(row.SourceHash, 64); output.OptionalText(row.ReaderIdentity, 64);
                output.OptionalText(row.Notice, 4096);
                output.Byte(row.Archive is { Route: not null } ? (byte)3 : row.Archive is not null ? (byte)1 :
                    row.Attachment is not null ? (byte)2 : (byte)0);
                if (row.Archive is { } archive)
                {
                    output.Text(archive.ContainerSha256, 64); output.Int32(archive.EntryIndex);
                    output.Text(archive.EntryName, 32767);
                }
                if (row.Attachment is { } attachment)
                {
                    output.Text(attachment.MessageSha256, 64); output.Int32(attachment.PartIndex);
                    output.Text(attachment.Name, 32767);
                }
                output.Boolean(row.Body is not null);
                if (row.Body is not { } body) continue;
                if (body.State != IndexTextReadState.Complete || body.Characters is < 0 or > 128L * 1024 * 1024 ||
                    body.Terms.Count > 131072) throw Invalid();
                output.Int64(body.Characters); output.Int32(body.Terms.Count);
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                string? previous = null; long accounted = 0;
                foreach (var term in body.Terms)
                {
                    if ((postings & 255) == 0) token.ThrowIfCancellationRequested();
                    if (++postings > 2000000 || !Pair(term) || !seen.Add(term) ||
                        previous is not null && StringComparer.Ordinal.Compare(previous, term) >= 0) throw Invalid();
                    previous = term; accounted += 128L + 2L * term.Length;
                    output.Text(term, 4);
                }
                if (accounted != body.AccountedBytes) throw Invalid();
            }
        }
    }

    internal static IndexGenerationPayload Decode(ReadOnlyMemory<byte> data, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (data.Length is < 8 or > MaximumBytes) throw Invalid();
        try
        {
            var input = new Input(data);
            if (!input.Raw(Magic.Length).Span.SequenceEqual(Magic)) throw Invalid();
            var definitionBytes = input.Count(BodyIndexDefinitionContract.MaximumBytes);
            var definition = BodyIndexDefinitionContract.Parse(input.Raw(definitionBytes));
            var generationId = input.Text(32); var fingerprint = input.Text(64);
            var created = Date(input.Int64());
            if (BodyIndexDefinitionContract.Fingerprint(definition.Scope) != fingerprint) throw Invalid();
            var count = input.Count(100000);
            var rows = new List<IndexSourceEntry>(Math.Min(count, 4096));
            var postings = 0; long retained = 0;
            for (var index = 0; index < count; index++)
            {
                token.ThrowIfCancellationRequested();
                var id = input.Text(32); var path = input.Text(32767);
                var size = input.OptionalNumber(); var modified = input.OptionalNumber();
                var coverage = (IndexBodyCoverage)input.Byte(); var confirmed = input.Boolean();
                var sourceHash = input.OptionalText(64); var readerIdentity = input.OptionalText(64);
                var notice = input.OptionalText(4096); var kind = input.Byte();
                ArchiveMemberReference? archive = null; MailAttachmentReference? attachment = null;
                if (kind is 1 or 3)
                {
                    if (size is null) throw Invalid();
                    archive = new() { ContainerPath = path, ContainerSha256 = input.Text(64),
                        EntryIndex = input.Int32(), EntryName = input.Text(32767), UncompressedSize = size.Value,
                        Route = kind == 3 ? ArchiveMemberRoute.ExpandedCompoundTar : null };
                }
                else if (kind == 2)
                {
                    if (size is null) throw Invalid();
                    attachment = new() { MessagePath = path, MessageSha256 = input.Text(64),
                        PartIndex = input.Int32(), Name = input.Text(32767), DecodedSize = size.Value };
                }
                else if (kind != 0) throw Invalid();
                ValidateArchiveRoute(definition.Scope, archive);
                IndexTextProjection? body = null;
                var hasBody = input.Boolean();
                if (hasBody != (coverage == IndexBodyCoverage.Complete)) throw Invalid();
                if (hasBody)
                {
                    var characters = input.Int64();
                    if (characters is < 0 or > 128L * 1024 * 1024) throw Invalid();
                    var termCount = input.Count(131072);
                    var terms = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    string? previous = null; long bytes = 0;
                    for (var termIndex = 0; termIndex < termCount; termIndex++)
                    {
                        if ((postings & 255) == 0) token.ThrowIfCancellationRequested();
                        if (++postings > 2000000) throw Invalid();
                        var term = input.Text(4);
                        if (!Pair(term) || !terms.Add(term) ||
                            previous is not null && StringComparer.Ordinal.Compare(previous, term) >= 0) throw Invalid();
                        previous = term; bytes += 128L + 2L * term.Length;
                        if (bytes > 64L * 1024 * 1024 - retained) throw Invalid();
                    }
                    body = IndexTextProjection.Complete(characters, terms, bytes);
                }
                var row = IndexSourceEntry.Create(id, path, size, modified is { } stamp ? Date(stamp) : null,
                    coverage, notice, confirmed, sourceHash, readerIdentity, body, archive, attachment);
                retained = checked(retained + row.AccountedBytes + (row.Body?.AccountedBytes ?? 0));
                if (retained > 64L * 1024 * 1024) throw Invalid();
                rows.Add(row);
            }
            input.End();
            token.ThrowIfCancellationRequested();
            var sources = IndexSourceCatalog.Create(rows, token);
            // Derive the table from validated entries instead of trusting a
            // serialized posting list which could omit a known source term.
            var generation = new BodyIndexGeneration(definition.Id, generationId, fingerprint, created, sources, token: token);
            token.ThrowIfCancellationRequested();
            return new(definition, generation);
        }
        catch (Exception error) when (error is ArgumentException or OverflowException or JsonException)
        { throw new InvalidDataException("索引代次内容无效，原文件保持不变。", error); }
    }

    private static DateTimeOffset Date(long ticks) => new(ticks, TimeSpan.Zero);
    private static void ValidateArchiveRoute(BodyIndexScope scope, ArchiveMemberReference? archive)
    {
        if (archive is null) return;
        var expected = scope.ExpandCompoundTar && ArchiveMemberContract.IsCompoundTarPath(archive.ContainerPath)
            ? ArchiveMemberRoute.ExpandedCompoundTar : (ArchiveMemberRoute?)null;
        if (!scope.SearchArchives || archive.Route != expected) throw Invalid();
    }
    private static bool Pair(string value) => value.Length is >= 2 and <= 4 &&
        PreviewLayoutContract.WellFormed(value) && value.EnumerateRunes().Count() == 2;
    private static InvalidDataException Invalid() => new("索引代次记录无效或超过限制。");

    private sealed class Output(byte[]? data)
    {
        internal int Position { get; private set; }
        private int Reserve(int count)
        {
            if (count < 0 || count > MaximumBytes - Position || data is not null && count > data.Length - Position) throw Invalid();
            var start = Position; Position += count; return start;
        }
        internal void Raw(ReadOnlySpan<byte> bytes)
        { var offset = Reserve(bytes.Length); if (data is not null) bytes.CopyTo(data.AsSpan(offset)); }
        internal void Byte(byte value)
        { var offset = Reserve(1); if (data is not null) data[offset] = value; }
        internal void Boolean(bool value) => Byte(value ? (byte)1 : (byte)0);
        internal void Int32(int value)
        { var offset = Reserve(4); if (data is not null) BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(offset, 4), value); }
        internal void Int64(long value)
        { var offset = Reserve(8); if (data is not null) BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(offset, 8), value); }
        internal void OptionalNumber(long? value) { Boolean(value is not null); if (value is { } number) Int64(number); }
        internal void Text(string value, int maximum)
        {
            if (value is null || value.Length > maximum || !PreviewLayoutContract.WellFormed(value)) throw Invalid();
            Int32(value.Length); var offset = Reserve(checked(value.Length * 2));
            if (data is not null) _ = Utf16.GetBytes(value.AsSpan(), data.AsSpan(offset, value.Length * 2));
        }
        internal void OptionalText(string? value, int maximum) { Boolean(value is not null); if (value is not null) Text(value, maximum); }
    }

    private sealed class Input(ReadOnlyMemory<byte> data)
    {
        private int position;
        internal ReadOnlyMemory<byte> Raw(int count)
        {
            if (count < 0 || count > data.Length - position) throw Invalid();
            var value = data.Slice(position, count); position += count; return value;
        }
        internal byte Byte() => Raw(1).Span[0];
        internal bool Boolean() => Byte() switch { 0 => false, 1 => true, _ => throw Invalid() };
        internal int Int32() => BinaryPrimitives.ReadInt32LittleEndian(Raw(4).Span);
        internal long Int64() => BinaryPrimitives.ReadInt64LittleEndian(Raw(8).Span);
        internal int Count(int maximum)
        { var count = Int32(); return count >= 0 && count <= maximum ? count : throw Invalid(); }
        internal long? OptionalNumber() => Boolean() ? Int64() : null;
        internal string Text(int maximum) => Utf16.GetString(Raw(checked(Count(maximum) * 2)).Span);
        internal string? OptionalText(int maximum) => Boolean() ? Text(maximum) : null;
        internal void End() { if (position != data.Length) throw Invalid(); }
    }
}

