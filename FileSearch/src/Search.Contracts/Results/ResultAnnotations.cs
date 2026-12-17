using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Search.Contracts;

// Processing marks are user notes, not read coverage or a matching conclusion.
public enum ResultProcessingMark { None, Todo, Reviewed, Irrelevant }
public enum ResultAnnotationBinding { RecordedObservation, ConfirmedCurrentContent, NeedsSourceConfirmation, ChangedObservation }

public sealed record ResultAnnotationKey(string JobId, string ItemId, long Sequence);
public sealed record ResultAnnotationSnapshot(ResultAnnotationKey Key, string SourceIdentity, long Revision,
    ResultProcessingMark Mark, string Note, DateTimeOffset UpdatedAt, string? SourceHash);
public sealed record ResultAnnotationEntry(ResultAnnotationKey Key, string? SourceIdentity, string? SourceHash,
    ResultAnnotationSnapshot? Annotation);
public sealed record ResultAnnotationReadRequest(ResultAnnotationKey[] Items,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? Boundary = null);
public sealed record ResultAnnotationReadResponse(ResultAnnotationEntry[] Items, long Boundary = 0);
public sealed record ResultAnnotationReceiptRequest(Guid CommandId);
public sealed record ResultAnnotationReceiptLookup(Guid CommandId, ResultAnnotationReceipt? Receipt);
public sealed record ResultAnnotationMutation(ResultAnnotationKey Key, string SourceIdentity, long ExpectedRevision,
    ResultProcessingMark Mark, string Note);
public sealed record ResultAnnotationMutationRequest(Guid CommandId, ResultAnnotationMutation[] Items);
public sealed record ResultAnnotationUndoRequest(Guid CommandId, Guid OriginalCommandId);
public sealed record ResultAnnotationVersion(ResultAnnotationKey Key, string SourceIdentity, long Revision);
public sealed record ResultAnnotationReceipt(Guid CommandId, string RequestHash, DateTimeOffset AppliedAt,
    ResultAnnotationVersion[] Items, Guid? UndoOf = null);

public static class ResultAnnotationContract
{
    // Worst-case escaped notes and repeated keys must fit one bounded IPC frame.
    public const int MaximumReadItems = 32;
    public const int MaximumMutationItems = 256;
    public const int MaximumNoteCharacters = 4096;
    public const int MaximumBatchNoteCharacters = 65536;
    public const int MaximumIdentityBytes = 524288;

    public static ResultAnnotationKey Copy(ResultAnnotationKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (!IdentityPart(key.JobId) || !IdentityPart(key.ItemId) || key.Sequence <= 0) throw Invalid();
        return key with { };
    }
    public static ResultAnnotationReadRequest Copy(ResultAnnotationReadRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Boundary is < 0 || request.Items is null || request.Items.Length is < 1 or > MaximumReadItems) throw Invalid();
        var items = request.Items.Select(Copy).ToArray();
        if (items.Distinct().Count() != items.Length) throw Invalid();
        return request with { Items = items };
    }
    public static ResultAnnotationMutationRequest Copy(ResultAnnotationMutationRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.CommandId == Guid.Empty || request.Items is null || request.Items.Length is < 1 or > MaximumMutationItems) throw Invalid();
        var items = new ResultAnnotationMutation[request.Items.Length]; long noteCharacters = 0;
        var keys = new HashSet<ResultAnnotationKey>();
        string? jobId = null;
        for (var index = 0; index < items.Length; index++)
        {
            var item = request.Items[index] ?? throw Invalid(); var key = Copy(item.Key); jobId ??= key.JobId;
            if (!keys.Add(key) || !Hash(item.SourceIdentity) || item.ExpectedRevision < 0 || item.ExpectedRevision == long.MaxValue ||
                !Enum.IsDefined(item.Mark) || !Note(item.Note) || key.JobId != jobId) throw Invalid();
            noteCharacters += item.Note.Length;
            if (noteCharacters > MaximumBatchNoteCharacters) throw Invalid();
            items[index] = item with { Key = key, SourceIdentity = item.SourceIdentity.ToUpperInvariant() };
        }
        var result = request with { Items = items.OrderBy(item => item.Key.ItemId, StringComparer.Ordinal).ThenBy(item => item.Key.Sequence).ToArray() };
        ValidatePayloadSize(result); return result;
    }
    public static ResultAnnotationSnapshot Copy(ResultAnnotationSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot); var key = Copy(snapshot.Key);
        if (!Hash(snapshot.SourceIdentity) || snapshot.Revision <= 0 || !Enum.IsDefined(snapshot.Mark) || !Note(snapshot.Note) ||
            snapshot.UpdatedAt.Offset != TimeSpan.Zero || snapshot.UpdatedAt == default ||
            snapshot.SourceHash is not null && !Hash(snapshot.SourceHash)) throw Invalid();
        return snapshot with { Key = key, SourceIdentity = snapshot.SourceIdentity.ToUpperInvariant(), SourceHash = snapshot.SourceHash?.ToUpperInvariant() };
    }
    public static ResultAnnotationEntry Copy(ResultAnnotationEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var key = Copy(entry.Key);
        if (entry.SourceIdentity is null)
        {
            if (entry.SourceHash is not null || entry.Annotation is not null) throw Invalid();
            return entry with { Key = key };
        }
        if (!Hash(entry.SourceIdentity) || entry.SourceHash is not null && !Hash(entry.SourceHash)) throw Invalid();
        var annotation = entry.Annotation is null ? null : Copy(entry.Annotation);
        if (annotation is not null && (annotation.Key != key ||
            !string.Equals(annotation.SourceIdentity, entry.SourceIdentity, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(annotation.SourceHash, entry.SourceHash, StringComparison.OrdinalIgnoreCase))) throw Invalid();
        return entry with { Key = key, SourceIdentity = entry.SourceIdentity.ToUpperInvariant(),
            SourceHash = entry.SourceHash?.ToUpperInvariant(), Annotation = annotation };
    }
    public static ResultAnnotationReadResponse Copy(ResultAnnotationReadResponse response, ResultAnnotationReadRequest request)
    {
        request = Copy(request); ArgumentNullException.ThrowIfNull(response);
        if (response.Boundary < 0 || request.Boundary is { } expectedBoundary && response.Boundary != expectedBoundary ||
            response.Items is null || response.Items.Length != request.Items.Length) throw Invalid();
        var items = new ResultAnnotationEntry[response.Items.Length];
        for (var index = 0; index < items.Length; index++)
        {
            var entry = Copy(response.Items[index]);
            if (entry.Key != request.Items[index] || entry.Annotation is { } annotation && annotation.Revision > response.Boundary) throw Invalid();
            items[index] = entry;
        }
        var result = new ResultAnnotationReadResponse(items, response.Boundary); ValidatePayloadSize(result); return result;
    }
    public static void ValidatePayloadSize<T>(T value)
    {
        if (JsonSerializer.SerializeToUtf8Bytes(value, Protocol.Json).Length > Protocol.MaxFrameBytes - 4096) throw Invalid();
    }
    public static ResultAnnotationUndoRequest Copy(ResultAnnotationUndoRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.CommandId == Guid.Empty || request.OriginalCommandId == Guid.Empty || request.CommandId == request.OriginalCommandId) throw Invalid();
        return request with { };
    }
    public static ResultAnnotationReceipt Copy(ResultAnnotationReceipt receipt)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        if (receipt.CommandId == Guid.Empty || !Hash(receipt.RequestHash) || receipt.AppliedAt.Offset != TimeSpan.Zero ||
            receipt.AppliedAt == default || receipt.UndoOf == Guid.Empty || receipt.UndoOf == receipt.CommandId ||
            receipt.Items is null || receipt.Items.Length is < 1 or > MaximumMutationItems) throw Invalid();
        var keys = new HashSet<ResultAnnotationKey>(); string? job = null;
        var items = new ResultAnnotationVersion[receipt.Items.Length];
        for (var index = 0; index < items.Length; index++)
        {
            var item = receipt.Items[index] ?? throw Invalid(); var key = Copy(item.Key); job ??= key.JobId;
            if (!keys.Add(key) || key.JobId != job || !Hash(item.SourceIdentity) || item.Revision <= 0) throw Invalid();
            items[index] = item with { Key = key, SourceIdentity = item.SourceIdentity.ToUpperInvariant() };
        }
        return receipt with { RequestHash = receipt.RequestHash.ToUpperInvariant(),
            Items = items.OrderBy(item => item.Key.ItemId, StringComparer.Ordinal).ThenBy(item => item.Key.Sequence).ToArray() };
    }
    public static string RequestHash(ResultAnnotationUndoRequest request) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(Copy(request), Protocol.Json)));
    public static string RequestHash(ResultAnnotationMutationRequest request) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(Copy(request), Protocol.Json)));

    // Explicit fields exclude mutable counts and match evidence. Updating a count
    // cannot silently transfer a mark, and source/path/container changes cannot
    // masquerade as the observation on which the user made the note.
    public static string SourceIdentity(ResultItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        _ = Copy(new ResultAnnotationKey(item.JobId, item.Id, item.Sequence));
        if (item.Path is not { Length: > 0 and <= 32768 } || !PreviewLayoutContract.WellFormed(item.Path) ||
            item.Size < 0 || item.Provider is not null && (item.Provider.Length > 128 || !PreviewLayoutContract.WellFormed(item.Provider)) ||
            item.SourceHash is not null && !Hash(item.SourceHash)) throw Invalid();
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var stream = new IdentityHashStream(hash);
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject(); writer.WriteNumber("version", 1);
            writer.WriteString("jobId", item.JobId); writer.WriteString("itemId", item.Id); writer.WriteNumber("sequence", item.Sequence);
            writer.WriteString("path", item.Path); writer.WriteNumber("size", item.Size);
            writer.WriteNumber("modifiedUtcTicks", item.Modified.UtcTicks); writer.WriteBoolean("directory", item.IsDirectory);
            writer.WriteString("sourceHash", item.SourceHash?.ToUpperInvariant()); writer.WriteString("provider", item.Provider);
            writer.WriteBoolean("changedDuringRead", item.ChangedDuringRead);
            writer.WritePropertyName("archiveMember"); JsonSerializer.Serialize(writer, item.ArchiveMember, Protocol.Json);
            writer.WritePropertyName("mailAttachment"); JsonSerializer.Serialize(writer, item.MailAttachment, Protocol.Json);
            writer.WriteEndObject(); writer.Flush();
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }
    public static ResultAnnotationBinding Binding(ResultAnnotationSnapshot snapshot, ResultItem observation, string? confirmedSourceHash = null)
    {
        snapshot = Copy(snapshot);
        if (confirmedSourceHash is not null && !Hash(confirmedSourceHash)) throw Invalid();
        if (snapshot.Key != new ResultAnnotationKey(observation.JobId, observation.Id, observation.Sequence) ||
            snapshot.SourceIdentity != SourceIdentity(observation) ||
            !string.Equals(snapshot.SourceHash, observation.SourceHash, StringComparison.OrdinalIgnoreCase)) return ResultAnnotationBinding.ChangedObservation;
        if (snapshot.SourceHash is null || observation.ChangedDuringRead) return ResultAnnotationBinding.NeedsSourceConfirmation;
        if (confirmedSourceHash is null) return ResultAnnotationBinding.RecordedObservation;
        return string.Equals(snapshot.SourceHash, confirmedSourceHash, StringComparison.OrdinalIgnoreCase)
            ? ResultAnnotationBinding.ConfirmedCurrentContent : ResultAnnotationBinding.ChangedObservation;
    }
    private static bool IdentityPart(string value) => value is { Length: > 0 and <= 256 } && !string.IsNullOrWhiteSpace(value) &&
        PreviewLayoutContract.WellFormed(value) && !value.Any(char.IsControl);
    private static bool Note(string value) => value is { Length: <= MaximumNoteCharacters } && PreviewLayoutContract.WellFormed(value) &&
        !value.Any(character => char.IsControl(character) && character is not ('\r' or '\n' or '\t'));
    private static bool Hash(string value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);
    private static ArgumentException Invalid() => new("结果标记的身份、备注或修订无效。");

    private sealed class IdentityHashStream(IncrementalHash hash) : Stream
    {
        private long written;
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => written;
        public override long Position { get => written; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));
        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (buffer.Length > MaximumIdentityBytes - written) throw Invalid();
            written += buffer.Length; hash.AppendData(buffer);
        }
    }
}
