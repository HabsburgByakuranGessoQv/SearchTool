using System.Buffers.Binary;
using System.Security.Cryptography;
using Search.Application.Indexing;
using Search.Contracts;

namespace Search.Infrastructure.Indexing;

// Snapshot bytes contain paths and derived text terms. Export requires an
// explicit local save. The SHA detects corruption, NOT a trustworthy author.
// No network, filesystem paths or source reads are performed by this codec.
internal static class BodyIndexSnapshotArchive
{
    private const int HeaderBytes = 44;
    private static ReadOnlySpan<byte> Magic => "FLSIDX01"u8;

    internal static async Task<ArchiveTransferReceipt> WriteAsync(IndexGenerationPayload source, Stream destination, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(source); ArgumentNullException.ThrowIfNull(destination);
        if (!destination.CanWrite) throw new ArgumentException("索引快照输出不可写。");
        var bytes = IndexGenerationCodec.Encode(source.Definition, source.Generation, token);
        var header = new byte[HeaderBytes];
        try
        {
            Magic.CopyTo(header); BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(8, 4), bytes.Length);
            SHA256.HashData(bytes).CopyTo(header, 12);
            using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            digest.AppendData(header); digest.AppendData(bytes);
            var hash = Convert.ToHexString(digest.GetHashAndReset());
            _ = new BodyIndexSnapshotContents(source, HeaderBytes + bytes.LongLength, hash).Summary;
            await destination.WriteAsync(header, token).ConfigureAwait(false);
            await destination.WriteAsync(bytes, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return new(HeaderBytes + bytes.LongLength, hash);
        }
        finally { CryptographicOperations.ZeroMemory(bytes); CryptographicOperations.ZeroMemory(header); }
    }

    internal static async Task<BodyIndexSnapshotContents> ReadAsync(Stream source, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (!source.CanRead) throw new ArgumentException("索引快照输入不可读。");
        token.ThrowIfCancellationRequested();
        var header = new byte[HeaderBytes]; byte[]? bytes = null;
        try
        {
            await source.ReadExactlyAsync(header, token).ConfigureAwait(false);
            if (!header.AsSpan(0, 8).SequenceEqual(Magic)) throw Invalid();
            var count = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(8, 4));
            if (count is < 8 or > IndexGenerationCodec.MaximumBytes) throw Invalid();
            bytes = GC.AllocateUninitializedArray<byte>(count);
            await source.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
            if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(bytes), header.AsSpan(12, 32))) throw Invalid();
            if (await source.ReadAsync(new byte[1], token).ConfigureAwait(false) != 0) throw Invalid();
            token.ThrowIfCancellationRequested();
            using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            digest.AppendData(header); digest.AppendData(bytes);
            var hash = Convert.ToHexString(digest.GetHashAndReset());
            return new(IndexGenerationCodec.Decode(bytes, token), HeaderBytes + count, hash);
        }
        finally
        {
            if (bytes is not null) CryptographicOperations.ZeroMemory(bytes);
            CryptographicOperations.ZeroMemory(header);
        }
    }
    private static InvalidDataException Invalid() => new("索引快照损坏、版本不支持或超过限制。");
}

// Keep the original projection private: an untrusted offline package may have
// valid checksums but fabricated omissions. Import NEVER promotes its negative
// evidence, even if the file hash and reader identity happen to match locally.
internal sealed class BodyIndexSnapshotContents
{
    private readonly IndexGenerationPayload original;
    private readonly long bytes;
    private readonly string hash;
    internal BodyIndexSnapshotContents(IndexGenerationPayload original, long bytes, string hash)
    { this.original = original; this.bytes = bytes; this.hash = hash; _ = Summary; }

    internal BodyIndexSnapshotSummary Summary
    {
        get
        {
            var entries = original.Generation.Sources.Entries;
            var complete = entries.Count(row => row.Coverage == IndexBodyCoverage.Complete);
            var names = entries.Count(row => row.Coverage == IndexBodyCoverage.NamesOnly);
            var result = new BodyIndexSnapshotSummary(original.Definition.Id, original.Generation.GenerationId, original.Definition.Name,
                original.Generation.CreatedUtc, entries.Count, complete, names, entries.Count - complete - names,
                original.Definition.Scope.Roots.ToArray(), bytes, hash);
            BodyIndexSnapshotContract.ValidateSummary(result);
            return result;
        }
    }

    internal IndexGenerationPayload PrepareImport(BodyIndexSnapshotImport originalCommand, DateTimeOffset importedUtc, CancellationToken token)
    {
        var command = BodyIndexSnapshotContract.Copy(originalCommand);
        if (command.SnapshotSha256 != hash || command.IndexId == original.Definition.Id ||
            command.CommandId == original.Generation.GenerationId) throw new ArgumentException("快照摘要或新索引身份不一致，未导入。");
        token.ThrowIfCancellationRequested();
        var mappings = command.Paths;
        var roots = original.Definition.Scope.Roots.Select(BodyIndexSnapshotContract.CanonicalPath).ToArray();
        if (roots.Length != mappings.Length || roots.Any(root => !mappings.Any(mapping =>
            string.Equals(mapping.SourceRoot, root, StringComparison.OrdinalIgnoreCase))))
            throw new ArgumentException("请为快照的每个根位置明确指定一个本机位置。");
        var definition = BodyIndexDefinitionContract.Copy(original.Definition with
        {
            Id = command.IndexId, Name = command.Name,
            Scope = original.Definition.Scope with { Roots = roots.Select(Map).ToArray(),
                ExcludedRoots = original.Definition.Scope.ExcludedRoots.Select(Map).ToArray() }
        });
        var parents = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var rows = new List<IndexSourceEntry>();
        foreach (var row in original.Generation.Sources.Entries)
        {
            token.ThrowIfCancellationRequested();
            var path = Map(row.Path);
            var priorPath = BodyIndexSnapshotContract.CanonicalPath(row.Path);
            if (parents.TryGetValue(path, out var prior) && !string.Equals(prior, priorPath, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("不同快照来源映射到了同一本机文件，未合并或覆盖。");
            parents[path] = priorPath;
            var coverage = row.Coverage == IndexBodyCoverage.Complete ? IndexBodyCoverage.Partial : row.Coverage;
            rows.Add(IndexSourceEntry.Create(row.EntryId, path, row.Size, row.ModifiedUtc, coverage,
                "此快照尚未在本机重新检查，无法确认当前文件是否变化。", false,
                row.SourceHash, row.ReaderIdentity, null,
                row.Archive is null ? null : row.Archive with { ContainerPath = path },
                row.Attachment is null ? null : row.Attachment with { MessagePath = path }));
        }
        var sources = IndexSourceCatalog.Create(rows, token);
        var generation = new BodyIndexGeneration(definition.Id, command.CommandId, BodyIndexDefinitionContract.Fingerprint(definition.Scope),
            importedUtc, sources, token: token);
        return new(definition, generation);

        string Map(string source)
        {
            var path = BodyIndexSnapshotContract.CanonicalPath(source);
            var mapping = mappings.Where(item => Within(path, item.SourceRoot)).OrderByDescending(item => item.SourceRoot.Length).FirstOrDefault()
                ?? throw new ArgumentException("快照包含未映射的来源或排除位置，未猜测位置。");
            var suffix = path[mapping.SourceRoot.Length..].TrimStart('\\');
            return BodyIndexSnapshotContract.CanonicalPath(suffix.Length == 0 ? mapping.TargetRoot :
                mapping.TargetRoot.TrimEnd('\\') + "\\" + suffix);
        }
    }

    private static bool Within(string path, string root) => string.Equals(path, root, StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith(root.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);
}

