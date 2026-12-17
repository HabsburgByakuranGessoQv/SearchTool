using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Search.Contracts;

// A non-compressed, bounded stream format. No filenames are interpreted and no
// archives are extracted. Reading stages untrusted records until the final seal;
// callers must not publish them from the callback.
public static class PortableWorkspaceArchive
{
    // The envelope framing remains version 1; payload capabilities use Header.Format.
    private static readonly byte[] Magic = Encoding.ASCII.GetBytes("FileSearchWorkspace\n1\n");
    private static readonly JsonSerializerOptions Json = new(Protocol.Json)
    {
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Converters = { new StrictTextConverter() }
    };

    // Bounded strict encoding for native staging. It must not replace invalid
    // UTF-16 silently before the final archive writer sees the original values.
    public static byte[] EncodeRecord(PortableWorkspaceRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        using var buffer = new RecordBuffer();
        JsonSerializer.Serialize(buffer, record, Json);
        Shape(Decode(buffer.Written));
        return buffer.Written.ToArray();
    }

    internal static byte[] EncodeMetadata<T>(T value, int maximumBytes)
    {
        if (maximumBytes is < 1 or > PortableWorkspaceContract.MaximumRecordBytes) throw new ArgumentOutOfRangeException(nameof(maximumBytes));
        using var buffer = new RecordBuffer(maximumBytes);
        JsonSerializer.Serialize(buffer, value, Json);
        return buffer.Written.ToArray();
    }

    public static async Task<PortableWorkspaceReceipt> WriteAsync(Stream destination,
        IAsyncEnumerable<PortableWorkspaceRecord> records, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentNullException.ThrowIfNull(records);
        if (!destination.CanWrite) throw new ArgumentException("输出流不可写。", nameof(destination));
        cancellationToken.ThrowIfCancellationRequested();
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var state = new RecordState();
        long bytes = Magic.Length;
        await destination.WriteAsync(Magic, cancellationToken).ConfigureAwait(false);
        hash.AppendData(Magic);
        await foreach (var record in records.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            using var buffer = new RecordBuffer();
            await JsonSerializer.SerializeAsync(buffer, record, Json, cancellationToken).ConfigureAwait(false);
            var data = buffer.Written;
            var parsed = Decode(data);
            if (parsed.Kind == "seal") throw PortableWorkspaceContract.Invalid("结束标记由写入器生成。");
            state.Accept(parsed);
            await Frame(data, true).ConfigureAwait(false);
        }
        state.Complete();
        var digest = Convert.ToHexString(hash.GetHashAndReset());
        using (var buffer = new RecordBuffer())
        {
            await JsonSerializer.SerializeAsync(buffer, new PortableWorkspaceRecord
            {
                Kind = "seal", Seal = new(state.Sessions, state.Records, state.Included, digest)
            }, Json, cancellationToken).ConfigureAwait(false);
            await Frame(buffer.Written, false).ConfigureAwait(false);
        }
        cancellationToken.ThrowIfCancellationRequested();
        return new(state.Header!, state.Sessions, state.Records, state.Included, bytes, digest);

        async Task Frame(ReadOnlyMemory<byte> payload, bool hashed)
        {
            if (payload.Length == 0 || payload.Length > PortableWorkspaceContract.MaximumRecordBytes ||
                bytes > PortableWorkspaceContract.MaximumBytes - sizeof(int) - payload.Length)
                throw PortableWorkspaceContract.Invalid("文件或单条记录超出容量。");
            var prefix = new byte[sizeof(int)];
            BinaryPrimitives.WriteInt32LittleEndian(prefix, payload.Length);
            await destination.WriteAsync(prefix, cancellationToken).ConfigureAwait(false);
            await destination.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
            bytes += prefix.Length + payload.Length;
            if (hashed) { hash.AppendData(prefix); hash.AppendData(payload.Span); }
        }
    }

    public static Task<PortableWorkspaceReceipt> ReadToStagingAsync(Stream source,
        Func<PortableWorkspaceRecord, CancellationToken, ValueTask> stage,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stage);
        return ReadPayloadToStagingAsync(source, (record, _, token) => stage(record, token), cancellationToken);
    }

    // The payload belongs to this callback invocation. A staging sink can keep
    // the exact bounded JSON instead of reserializing or normalizing old facts.
    public static async Task<PortableWorkspaceReceipt> ReadPayloadToStagingAsync(Stream source,
        Func<PortableWorkspaceRecord, ReadOnlyMemory<byte>, CancellationToken, ValueTask> stage,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source); ArgumentNullException.ThrowIfNull(stage);
        if (!source.CanRead) throw new ArgumentException("输入流不可读。", nameof(source));
        cancellationToken.ThrowIfCancellationRequested();
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var marker = new byte[Magic.Length];
        await ReadExactly(marker).ConfigureAwait(false);
        if (!marker.AsSpan().SequenceEqual(Magic)) throw PortableWorkspaceContract.Invalid("无法识别文件类型或版本。");
        hash.AppendData(marker);
        long bytes = marker.Length;
        var state = new RecordState();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var prefix = new byte[sizeof(int)];
            await ReadExactly(prefix).ConfigureAwait(false);
            var length = BinaryPrimitives.ReadInt32LittleEndian(prefix);
            if (length <= 0 || length > PortableWorkspaceContract.MaximumRecordBytes ||
                bytes > PortableWorkspaceContract.MaximumBytes - prefix.Length - length)
                throw PortableWorkspaceContract.Invalid("文件或单条记录超出容量。");
            var payload = new byte[length];
            await ReadExactly(payload).ConfigureAwait(false);
            bytes += prefix.Length + length;
            var record = Decode(payload);
            if (record.Kind == "seal")
            {
                Shape(record);
                state.Complete();
                var digest = Convert.ToHexString(hash.GetHashAndReset());
                var seal = record.Seal!;
                if (seal.Sessions != state.Sessions || seal.Records != state.Records ||
                    seal.IncludedResults != state.Included || seal.Sha256 != digest)
                    throw PortableWorkspaceContract.Invalid("完整性摘要或实际记录数不一致。");
                var trailing = new byte[1];
                if (await source.ReadAsync(trailing, cancellationToken).ConfigureAwait(false) != 0)
                    throw PortableWorkspaceContract.Invalid("结束标记之后还有数据。");
                cancellationToken.ThrowIfCancellationRequested();
                return new(state.Header!, state.Sessions, state.Records, state.Included, bytes, digest);
            }
            state.Accept(record);
            hash.AppendData(prefix); hash.AppendData(payload);
            await stage(record, payload, cancellationToken).ConfigureAwait(false);
        }

        async Task ReadExactly(Memory<byte> target)
        {
            try { await source.ReadExactlyAsync(target, cancellationToken).ConfigureAwait(false); }
            catch (EndOfStreamException error)
            { throw new InvalidDataException("会话/工作区文件尚未完整写入或已经截断。", error); }
        }
    }

    private static PortableWorkspaceRecord Decode(ReadOnlyMemory<byte> bytes)
    {
        try
        {
            using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = Json.MaxDepth });
            Duplicates(document.RootElement);
            return document.RootElement.Deserialize<PortableWorkspaceRecord>(Json)
                ?? throw PortableWorkspaceContract.Invalid("记录为空。");
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException)
        { throw new InvalidDataException("会话/工作区记录损坏或包含不支持的字段。", error); }
    }

    private static void Duplicates(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var property in value.EnumerateObject())
            {
                if (!names.Add(property.Name)) throw PortableWorkspaceContract.Invalid("记录包含重复字段。");
                Duplicates(property.Value);
            }
        }
        else if (value.ValueKind == JsonValueKind.Array)
            foreach (var item in value.EnumerateArray()) Duplicates(item);
        else if (value.ValueKind == JsonValueKind.String && !PreviewLayoutContract.WellFormed(value.GetString()!))
            throw PortableWorkspaceContract.Invalid("文件包含不完整的 Unicode 文字。");
    }

    private static void Shape(PortableWorkspaceRecord value)
    {
        var count = (value.Header is null ? 0 : 1) + (value.Session is null ? 0 : 1) +
            (value.Result is null ? 0 : 1) + (value.Seal is null ? 0 : 1);
        if (count != 1 || (value.Kind switch
        {
            "header" => value.Header is null,
            "session" => value.Session is null,
            "result" => value.Result is null,
            "seal" => value.Seal is null,
            _ => true
        })) throw PortableWorkspaceContract.Invalid("记录类型或内容不一致。");
    }

    private sealed class StrictTextConverter : JsonConverter<string>
    {
        public override string? Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
        {
            var value = reader.GetString();
            if (value is not null && !PreviewLayoutContract.WellFormed(value))
                throw PortableWorkspaceContract.Invalid("文件包含不完整的 Unicode 文字。");
            return value;
        }
        public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options)
        {
            if (!PreviewLayoutContract.WellFormed(value))
                throw PortableWorkspaceContract.Invalid("文件包含不完整的 Unicode 文字。");
            writer.WriteStringValue(value);
        }
    }

    private sealed class RecordState
    {
        internal PortableWorkspaceHeader? Header { get; private set; }
        internal int Sessions { get; private set; }
        internal long Records { get; private set; }
        internal long Included { get; private set; }
        private readonly HashSet<string> jobs = new(StringComparer.Ordinal);
        private PortableWorkspaceSession? current;
        private long sessionRecords, sessionIncluded, lastSequence;

        internal void Accept(PortableWorkspaceRecord value)
        {
            Shape(value);
            switch (value.Kind)
            {
                case "header":
                    if (Header is not null) throw PortableWorkspaceContract.Invalid("文件头重复或位置无效。");
                    PortableWorkspaceContract.ValidateHeader(value.Header!);
                    Header = value.Header; break;
                case "session":
                    if (Header is null || Sessions >= Header.SessionCount) throw PortableWorkspaceContract.Invalid("会话数量或顺序无效。");
                    FinishSession();
                    PortableWorkspaceContract.ValidateSession(value.Session!, Header.Format);
                    PortableSearchHistory.ValidateTask(Header.SearchGroups, value.Session!.Job.Id, value.Session.Job.Started);
                    if (Header.Format < 2 && value.Session!.AnnotationBoundary is not null)
                        throw PortableWorkspaceContract.Invalid("旧版会话不能携带未声明的标记载荷。");
                    if (!jobs.Add(value.Session!.Job.Id)) throw PortableWorkspaceContract.Invalid("会话身份重复。");
                    current = value.Session; sessionRecords = sessionIncluded = lastSequence = 0; Sessions++; break;
                case "result":
                    if (current is null || sessionRecords >= current.RecordCount ||
                        Records >= PortableWorkspaceContract.MaximumRecords)
                        throw PortableWorkspaceContract.Invalid("结果数量或顺序无效。");
                    PortableWorkspaceContract.ValidateResult(value.Result!, current, Header!.Format);
                    if (value.Result!.Item.Sequence <= lastSequence) throw PortableWorkspaceContract.Invalid("结果版本必须严格递增。");
                    lastSequence = value.Result.Item.Sequence; sessionRecords++; Records++;
                    if (value.Result.Role == PortableResultRole.Snapshot)
                    {
                        sessionIncluded++; Included++;
                        if (sessionIncluded > current.IncludedCount) throw PortableWorkspaceContract.Invalid("所存结果数量不一致。");
                    }
                    break;
                default: throw PortableWorkspaceContract.Invalid("记录顺序无效。");
            }
        }

        internal void Complete()
        {
            FinishSession();
            if (Header is null || Sessions != Header.SessionCount || !jobs.Contains(Header.ActiveJobId))
                throw PortableWorkspaceContract.Invalid("会话不完整或当前会话不存在。");
        }

        private void FinishSession()
        {
            if (current is not null && (sessionRecords != current.RecordCount || sessionIncluded != current.IncludedCount))
                throw PortableWorkspaceContract.Invalid("会话结果尚未完整写入。");
        }
    }

    private sealed class RecordBuffer(int maximumBytes = PortableWorkspaceContract.MaximumRecordBytes) : Stream
    {
        private readonly MemoryStream buffer = new();
        internal ReadOnlyMemory<byte> Written => buffer.GetBuffer().AsMemory(0, checked((int)buffer.Length));
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => buffer.Length;
        public override long Position { get => buffer.Position; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override Task FlushAsync(CancellationToken token) { token.ThrowIfCancellationRequested(); return Task.CompletedTask; }
        public override void Write(byte[] bytes, int offset, int count)
        {
            ArgumentNullException.ThrowIfNull(bytes);
            ArgumentOutOfRangeException.ThrowIfNegative(offset); ArgumentOutOfRangeException.ThrowIfNegative(count);
            if (offset > bytes.Length - count) throw new ArgumentException("写入范围无效。");
            Write(bytes.AsSpan(offset, count));
        }
        public override void Write(ReadOnlySpan<byte> bytes)
        {
            if (buffer.Length > maximumBytes - bytes.Length)
                throw PortableWorkspaceContract.Invalid("单条记录超出容量。");
            buffer.Write(bytes);
        }
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> bytes, CancellationToken token = default)
        { token.ThrowIfCancellationRequested(); Write(bytes.Span); return ValueTask.CompletedTask; }
        public override Task WriteAsync(byte[] bytes, int offset, int count, CancellationToken token)
        { token.ThrowIfCancellationRequested(); Write(bytes, offset, count); return Task.CompletedTask; }
        public override int Read(byte[] bytes, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        protected override void Dispose(bool disposing) { if (disposing) buffer.Dispose(); base.Dispose(disposing); }
    }
}

