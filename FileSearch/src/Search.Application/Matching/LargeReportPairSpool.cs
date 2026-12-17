using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using Search.Contracts;

namespace Search.Application;

// Stores one large cell's locations encrypted; dictionaries grow with distinct words, not hits.
internal sealed class LargeReportPairSpool : IDisposable
{
    private const int TagLength = 16, MaxPayload = 1048576;
    private readonly Stream file;
    private readonly byte[] key;
    private readonly byte[] indexKey = [];
    private readonly byte[] prefix;
    private readonly AesGcm cipher;
    private readonly Dictionary<int, long> tails = [], nextPair = [];
    private long first = -1, last = -1, records, nonce;
    private bool disposed;

    internal LargeReportPairSpool(Func<Stream>? open = null)
    {
        key = RandomNumberGenerator.GetBytes(32);
        try
        {
            prefix = RandomNumberGenerator.GetBytes(4);
            indexKey = HMACSHA256.HashData(key, "FileSearch.ReportIndex.v1"u8);
            cipher = new AesGcm(key, TagLength);
            try
            {
                file = (open ?? LineEvidenceScratch.Open)();
                if (!file.CanRead || !file.CanWrite || !file.CanSeek || file.Length != 0)
                { file.Dispose(); throw new IOException("报告暂存位置无效。"); }
            }
            catch { cipher.Dispose(); CryptographicOperations.ZeroMemory(indexKey); throw; }
        }
        catch { CryptographicOperations.ZeroMemory(indexKey); CryptographicOperations.ZeroMemory(key); throw; }
    }

    internal void AppendRaw(int word, HitNavigationLocation location)
    {
        var position = AppendLocation(location);
        if (tails.TryGetValue(word, out var tail)) WritePointer(tail, 8, position);
        else nextPair.Add(word, position);
        tails[word] = position;
    }

    internal void AppendUnpaired(HitNavigationLocation location) => AppendLocation(location);

    internal void Pair(int word, HitNavigationLocation alternative)
    {
        if (!nextPair.TryGetValue(word, out var raw) || raw < 0) throw new InvalidDataException("报告配对位置无法确认。");
        var next = ReadPointer(raw, 8);
        var prior = ReadPointer(raw, 16);
        if (prior != -1 || next != -1 && next <= raw) throw new InvalidDataException("报告配对位置无效。");
        var position = AppendEncrypted(alternative, 2);
        WritePointer(raw, 16, position);
        nextPair[word] = next;
    }

    internal void Emit(Action<HitNavigationLocation> output, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(output);
        var current = first;
        for (long index = 0; index < records; index++)
        {
            token.ThrowIfCancellationRequested();
            if (current < 0) throw new InvalidDataException("报告暂存内容不完整。");
            var next = ReadPointer(current, 0);
            var alternative = ReadPointer(current, 16);
            if (alternative < -1) throw new InvalidDataException("报告配对索引无效。");
            var primary = ReadEncrypted<HitNavigationLocation>(current + 40, 1);
            if (alternative >= 0)
            {
                var second = ReadEncrypted<HitNavigationLocation>(alternative, 2);
                primary = primary with { Alternative = new(second.Offset, second.Length, second.Word, second.Location,
                    second.RuleIds, second.ContextOffset, second.ContextText) };
            }
            output(primary);
            if (next != -1 && next <= current) throw new InvalidDataException("报告暂存顺序无效。");
            current = next;
        }
        if (current != -1) throw new InvalidDataException("报告暂存数量无效。");
    }

    private long AppendLocation(HitNavigationLocation location)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        file.Position = file.Length;
        var position = file.Position;
        Span<byte> pointers = stackalloc byte[40]; pointers[..24].Fill(0xff);
        SignPointers(position, pointers); file.Write(pointers);
        _ = AppendEncrypted(location, 1);
        if (last >= 0) WritePointer(last, 0, position); else first = position;
        last = position; records = checked(records + 1);
        return position;
    }

    private long AppendEncrypted<T>(T value, byte kind)
    {
        file.Position = file.Length;
        var position = file.Position; var sequence = checked(nonce++);
        var plain = JsonSerializer.SerializeToUtf8Bytes(value, Protocol.Json);
        try
        {
            if (plain.Length is < 1 or > MaxPayload) throw new InvalidDataException("报告位置内容过大。");
            var encrypted = new byte[plain.Length]; var tag = new byte[TagLength];
            Span<byte> head = stackalloc byte[12];
            BinaryPrimitives.WriteInt32LittleEndian(head, plain.Length);
            BinaryPrimitives.WriteInt64LittleEndian(head[4..], sequence);
            cipher.Encrypt(Nonce(sequence), plain, encrypted, tag, Associated(position, kind));
            file.Write(head); file.Write(encrypted); file.Write(tag);
            return position;
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    private T ReadEncrypted<T>(long position, byte kind)
    {
        if (position < 0 || position > file.Length - 12) throw new InvalidDataException("报告暂存位置无效。");
        file.Position = position;
        Span<byte> head = stackalloc byte[12]; file.ReadExactly(head);
        var length = BinaryPrimitives.ReadInt32LittleEndian(head);
        var sequence = BinaryPrimitives.ReadInt64LittleEndian(head[4..]);
        if (length is < 1 or > MaxPayload || sequence < 0 || sequence >= nonce || length > file.Length - file.Position - TagLength)
            throw new InvalidDataException("报告暂存长度无效。");
        var encrypted = new byte[length]; var plain = new byte[length]; var tag = new byte[TagLength];
        try
        {
            file.ReadExactly(encrypted); file.ReadExactly(tag);
            cipher.Decrypt(Nonce(sequence), encrypted, tag, plain, Associated(position, kind));
            return JsonSerializer.Deserialize<T>(plain, Protocol.Json) ?? throw new InvalidDataException("报告暂存内容为空。");
        }
        catch (CryptographicException error) { throw new InvalidDataException("报告暂存内容无法确认。", error); }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    private long ReadPointer(long position, int offset)
    {
        Span<byte> pointers = stackalloc byte[40]; ReadPointers(position, pointers);
        return BinaryPrimitives.ReadInt64LittleEndian(pointers[offset..]);
    }
    private void WritePointer(long position, int offset, long value)
    {
        Span<byte> pointers = stackalloc byte[40]; ReadPointers(position, pointers);
        BinaryPrimitives.WriteInt64LittleEndian(pointers[offset..], value); SignPointers(position, pointers);
        file.Position = position; file.Write(pointers);
    }
    private void ReadPointers(long position, Span<byte> pointers)
    {
        if (position < 0 || position > file.Length - pointers.Length) throw new InvalidDataException("报告暂存索引无效。");
        file.Position = position; file.ReadExactly(pointers);
        Span<byte> expected = stackalloc byte[16]; pointers[24..].CopyTo(expected);
        SignPointers(position, pointers);
        if (!CryptographicOperations.FixedTimeEquals(expected, pointers[24..]))
            throw new InvalidDataException("报告暂存索引无法确认。");
    }
    private void SignPointers(long position, Span<byte> pointers)
    {
        Span<byte> input = stackalloc byte[32];
        BinaryPrimitives.WriteInt64LittleEndian(input, position); pointers[..24].CopyTo(input[8..]);
        Span<byte> digest = stackalloc byte[32]; HMACSHA256.HashData(indexKey, input, digest);
        digest[..16].CopyTo(pointers[24..]); CryptographicOperations.ZeroMemory(digest);
    }
    private byte[] Nonce(long sequence)
    {
        var bytes = new byte[12]; prefix.CopyTo(bytes, 0); BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(4), sequence); return bytes;
    }
    private static byte[] Associated(long position, byte kind)
    {
        var bytes = new byte[9]; BinaryPrimitives.WriteInt64LittleEndian(bytes, position); bytes[8] = kind; return bytes;
    }
    public void Dispose()
    {
        if (disposed) return; disposed = true;
        try { file.Dispose(); }
        finally { cipher.Dispose(); CryptographicOperations.ZeroMemory(key); CryptographicOperations.ZeroMemory(indexKey); }
    }
}
