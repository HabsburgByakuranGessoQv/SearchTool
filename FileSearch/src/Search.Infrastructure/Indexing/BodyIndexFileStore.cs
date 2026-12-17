using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using Search.Application.Indexing;
using Search.Contracts;

namespace Search.Infrastructure.Indexing;

internal sealed record BodyIndexPublicationLookup(IndexGenerationPayload? Payload, bool Uncommitted, string? CommandFingerprint = null);

internal sealed record BodyIndexStoredSnapshot(IndexGenerationPayload? Payload, bool DirectoryExists,
    int Commits, int OrphanedFiles, int Files, long StoredBytes, long CapacityBytes);

internal enum IndexPublicationStage { BeforePayload, PayloadPublished, BeforeCommit, CommitPublished }

// Append-only publication: immutable encrypted payload first, authenticated
// receipt last. No replace, truncation, inferred recovery, or automatic deletion.
// The bounded journal needs explicit maintenance before its ceiling is reached.
internal sealed class BodyIndexFileStore : IBodyIndexGenerationStore
{
    internal const int MaximumCommits = 128;
    internal const long MaximumCapacity = 512L * 1024 * 1024;
    private readonly string dataDirectory;
    private readonly string indexId;
    private readonly BodyIndexDefinition? definition;
    private readonly long capacity;
    private readonly string? commandFingerprint;
    private readonly bool requireEmpty;
    private readonly Action<IndexPublicationStage>? checkpoint;

    internal BodyIndexFileStore(string dataDirectory, BodyIndexDefinition definition,
        long capacity = 256L * 1024 * 1024, Action<IndexPublicationStage>? checkpoint = null, string? commandFingerprint = null, bool requireEmpty = false)
        : this(dataDirectory, definition?.Id ?? throw new ArgumentNullException(nameof(definition)), definition, capacity, checkpoint, commandFingerprint, requireEmpty) { }

    private BodyIndexFileStore(string dataDirectory, string indexId, BodyIndexDefinition? definition, long capacity,
        Action<IndexPublicationStage>? checkpoint, string? commandFingerprint = null, bool requireEmpty = false)
    {
        if (string.IsNullOrWhiteSpace(dataDirectory) || !BodyIndexDefinitionContract.Id(indexId) || capacity is < 1 or > MaximumCapacity)
            throw new ArgumentException("索引存储配置无效。");
        this.dataDirectory = dataDirectory; this.indexId = indexId;
        this.definition = definition is null ? null : BodyIndexDefinitionContract.Copy(definition);
        if (commandFingerprint is not null && !IndexCommitReceipt.Hash(commandFingerprint)) throw new ArgumentException("索引命令摘要无效。");
        this.capacity = capacity; this.checkpoint = checkpoint; this.commandFingerprint = commandFingerprint; this.requireEmpty = requireEmpty;
    }

    internal static BodyIndexFileStore OpenExisting(string dataDirectory, string indexId) =>
        new(dataDirectory, indexId, null, 256L * 1024 * 1024, null);

    public async Task<BodyIndexGeneration?> ReadCurrentAsync(string indexId, CancellationToken token) =>
        (await ReadPayloadAsync(indexId, token).ConfigureAwait(false))?.Generation;

    internal async Task<IndexGenerationPayload?> ReadPayloadAsync(string indexId, CancellationToken token) =>
        (await ReadSnapshotAsync(indexId, token).ConfigureAwait(false)).Payload;

    internal Task<BodyIndexStoredSnapshot> ReadSnapshotAsync(string indexId, CancellationToken token) => Task.Run(async () =>
    {
        ValidateIndex(indexId);
        token.ThrowIfCancellationRequested();
        IndexStorageDirectory directory;
        try { directory = new(dataDirectory, indexId, create: false); }
        catch (IndexStorageMissingException) { return new BodyIndexStoredSnapshot(null, false, 0, 0, 0, 0, capacity); }
        using (directory)
        {
            FileStream publication;
            try { publication = directory.LockPublication(create: false); }
            catch (FileNotFoundException) when (directory.ListNames().Length == 0) { return new BodyIndexStoredSnapshot(null, true, 0, 0, 0, 0, capacity); }
            using (publication)
            {
                var inventory = await InspectAsync(directory, token).ConfigureAwait(false);
                var payload = await ReadCurrentAsync(directory, inventory, token).ConfigureAwait(false);
                return new BodyIndexStoredSnapshot(payload, true, inventory.Receipts.Count,
                    inventory.Files.Count - inventory.Receipts.Count * 2, inventory.Files.Count, inventory.Bytes, capacity);
            }
        }
    }, token);

    internal async Task<IndexGenerationPayload?> ReadPublishedAsync(string generationId, CancellationToken token) =>
        (await ReadPublicationAsync(generationId, token).ConfigureAwait(false)).Payload;

    internal Task<BodyIndexPublicationLookup> ReadPublicationAsync(string generationId, CancellationToken token) => Task.Run(async () =>
    {
        if (!BodyIndexDefinitionContract.Id(generationId)) throw new ArgumentException("索引代次标识无效。");
        token.ThrowIfCancellationRequested();
        IndexStorageDirectory directory;
        try { directory = new(dataDirectory, indexId, create: false); }
        catch (IndexStorageMissingException) { return new BodyIndexPublicationLookup(null, false); }
        using (directory)
        {
            FileStream publication;
            try { publication = directory.LockPublication(create: false); }
            catch (FileNotFoundException) when (directory.ListNames().Length == 0) { return new BodyIndexPublicationLookup(null, false); }
            using (publication)
            {
                var inventory = await InspectAsync(directory, token).ConfigureAwait(false);
                var receipt = inventory.Receipts.SingleOrDefault(value => value.Value.GenerationId == generationId);
                return receipt is null ? new BodyIndexPublicationLookup(null, inventory.Files.ContainsKey(generationId + ".generation")) :
                    new BodyIndexPublicationLookup(await ReadGenerationAsync(directory, inventory, receipt, token).ConfigureAwait(false), false, receipt.Value.CommandFingerprint);
            }
        }
    }, token);

    public Task<IndexPublicationResult> PublishAsync(BodyIndexGeneration candidate, string? expectedGeneration,
        CancellationToken token) => Task.Run(async () =>
    {
        ArgumentNullException.ThrowIfNull(candidate);
        var publicationDefinition = definition ?? throw new InvalidOperationException("只读索引存储未配置构建定义，不能写入。");
        ValidateIndex(candidate.IndexId);
        if (expectedGeneration is not null && !BodyIndexDefinitionContract.Id(expectedGeneration))
            throw new ArgumentException("预期索引代次无效。");
        token.ThrowIfCancellationRequested();
        using var directory = new IndexStorageDirectory(dataDirectory, indexId, create: true);
        using var publication = directory.LockPublication(create: true);
        var inventory = await InspectAsync(directory, token).ConfigureAwait(false);
        var current = inventory.Receipts.LastOrDefault();
        if (current?.Value.GenerationId != expectedGeneration) return IndexPublicationResult.Conflict;
        if (requireEmpty && inventory.Files.Count != 0)
            throw new IOException("新索引目标已有内容，未借用、覆盖或清理。");
        // Confirm the recorded current payload before adding a successor.
        _ = await ReadCurrentAsync(directory, inventory, token).ConfigureAwait(false);
        if (inventory.Receipts.Count >= MaximumCommits || inventory.Files.Count > IndexStorageDirectory.MaximumFiles - 2)
            throw new IOException("索引保留记录已达到上限，需要明确整理后再更新；旧代次未改动。");
        var payloadName = candidate.GenerationId + ".generation";
        var receiptName = candidate.GenerationId + ".commit";
        if (inventory.Files.ContainsKey(payloadName) || inventory.Files.ContainsKey(receiptName))
            throw new IOException("该索引代次标识已存在，未覆盖或重试。");
        var payload = IndexGenerationProtection.Protect(publicationDefinition, candidate, token);
        try
        {
            var receipt = new IndexCommitReceipt(candidate.IndexId, candidate.GenerationId,
                (current?.Value.Sequence ?? 0) + 1, current?.Hash,
                Convert.ToHexString(SHA256.HashData(payload)), payload.Length, commandFingerprint).Protect(token);
            try
            {
                if (inventory.Bytes > capacity - payload.LongLength - receipt.LongLength)
                    throw new IOException("索引持久保存容量不足，旧代次和未确认文件均已保留。");
                checkpoint?.Invoke(IndexPublicationStage.BeforePayload);
                token.ThrowIfCancellationRequested();
                await PublishFileAsync(directory, payloadName, payload, null, token).ConfigureAwait(false);
                checkpoint?.Invoke(IndexPublicationStage.PayloadPublished);
                token.ThrowIfCancellationRequested();
                await PublishFileAsync(directory, receiptName, receipt,
                    () => checkpoint?.Invoke(IndexPublicationStage.BeforeCommit), token).ConfigureAwait(false);
                // Receipt rename and flush succeeded. A late cancellation cannot
                // turn this confirmed commit into a reported rollback.
                checkpoint?.Invoke(IndexPublicationStage.CommitPublished);
                return IndexPublicationResult.Published;
            }
            finally { CryptographicOperations.ZeroMemory(receipt); }
        }
        finally { CryptographicOperations.ZeroMemory(payload); }
    }, token);

    private async Task<Inventory> InspectAsync(IndexStorageDirectory directory, CancellationToken token)
    {
        var files = new Dictionary<string, IndexStorageFileStamp>(StringComparer.Ordinal);
        var receipts = new List<Receipt>();
        long bytes = 0;
        foreach (var name in directory.ListNames())
        {
            token.ThrowIfCancellationRequested();
            using var input = directory.OpenRead(name);
            var stamp = IndexStorageDirectory.Stamp(input.SafeFileHandle);
            bytes = checked(bytes + stamp.Bytes);
            if (bytes > MaximumCapacity) throw new IOException("索引目录超过安全检查容量，原内容已保留。");
            files.Add(name, stamp);
            if (!IndexStorageDirectory.IsReceipt(name)) continue;
            if (receipts.Count >= MaximumCommits) throw new IOException("索引提交记录超过上限。");
            var encrypted = await ReadBytesAsync(input, IndexCommitReceipt.MaximumBytes, token).ConfigureAwait(false);
            try
            {
                var value = IndexCommitReceipt.Unprotect(encrypted, indexId, IndexStorageDirectory.Id(name), token);
                receipts.Add(new(value, Convert.ToHexString(SHA256.HashData(encrypted))));
            }
            finally { CryptographicOperations.ZeroMemory(encrypted); }
        }
        receipts.Sort((left, right) => left.Value.Sequence.CompareTo(right.Value.Sequence));
        Receipt? previous = null;
        foreach (var receipt in receipts)
        {
            token.ThrowIfCancellationRequested();
            if (receipt.Value.Sequence != (previous?.Value.Sequence ?? 0) + 1 ||
                receipt.Value.PreviousReceiptHash != previous?.Hash ||
                !files.TryGetValue(receipt.Value.GenerationId + ".generation", out var payload) ||
                payload.Bytes != receipt.Value.PayloadBytes)
                throw new InvalidDataException("索引提交链不连续或缺少对应代次，未猜测当前状态。");
            previous = receipt;
        }
        // Unreceipted payloads and pending files count toward capacity but are
        // never promoted or deleted. They can be reconciled explicitly later.
        return new(files, receipts, bytes);
    }

    private async Task<IndexGenerationPayload?> ReadCurrentAsync(IndexStorageDirectory directory, Inventory inventory,
        CancellationToken token)
    {
        var latest = inventory.Receipts.LastOrDefault();
        return latest is null ? null : await ReadGenerationAsync(directory, inventory, latest, token).ConfigureAwait(false);
    }

    private async Task<IndexGenerationPayload> ReadGenerationAsync(IndexStorageDirectory directory, Inventory inventory,
        Receipt latest, CancellationToken token)
    {
        var name = latest.Value.GenerationId + ".generation";
        using var input = directory.OpenRead(name, inventory.Files[name]);
        var encrypted = await ReadBytesAsync(input, IndexGenerationProtection.MaximumBytes, token).ConfigureAwait(false);
        try
        {
            if (Convert.ToHexString(SHA256.HashData(encrypted)) != latest.Value.PayloadHash)
                throw new InvalidDataException("当前索引代次与提交记录不一致，未回退冒充当前状态。");
            return IndexGenerationProtection.Unprotect(encrypted, indexId, latest.Value.GenerationId, token);
        }
        finally { CryptographicOperations.ZeroMemory(encrypted); }
    }

    private static async Task PublishFileAsync(IndexStorageDirectory directory, string name, byte[] bytes,
        Action? beforePublication, CancellationToken token)
    {
        var pending = directory.Create();
        Exception? failure = null;
        try
        {
            await pending.Stream.WriteAsync(bytes, token).ConfigureAwait(false);
            await pending.Stream.FlushAsync(token).ConfigureAwait(false);
            pending.Stream.Flush(flushToDisk: true);
            beforePublication?.Invoke();
            token.ThrowIfCancellationRequested();
            pending.Publish(directory.Root, name);
            pending.Stream.Flush(flushToDisk: true);
        }
        catch (Exception error) { failure = error; }
        if (failure is not null)
        {
            try { pending.Discard(); }
            catch (Exception cleanup) { failure = new AggregateException("索引写入及暂存清理均失败，已保留两个故障。", failure, cleanup); }
        }
        try { pending.Dispose(); }
        catch (Exception cleanup) { failure = failure is null ? cleanup : new AggregateException("索引写入及关闭均失败。", failure, cleanup); }
        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private static async Task<byte[]> ReadBytesAsync(FileStream input, int maximum, CancellationToken token)
    {
        var size = input.Length;
        if (size is < 1 || size > maximum) throw new InvalidDataException("索引记录长度超出边界。");
        var bytes = new byte[checked((int)size)];
        try
        {
            await input.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
            if (input.Position != input.Length) throw new InvalidDataException("索引记录读取期间变化。");
            token.ThrowIfCancellationRequested();
            return bytes;
        }
        catch { CryptographicOperations.ZeroMemory(bytes); throw; }
    }

    private void ValidateIndex(string indexId)
    {
        if (!BodyIndexDefinitionContract.Id(indexId) || indexId != this.indexId)
            throw new ArgumentException("索引存储身份不匹配。");
    }
    private sealed record Receipt(IndexCommitReceipt Value, string Hash);
    private sealed record Inventory(Dictionary<string, IndexStorageFileStamp> Files, List<Receipt> Receipts, long Bytes);
}
