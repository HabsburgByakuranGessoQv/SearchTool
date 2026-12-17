using System.Buffers;
using System.Buffers.Binary;
using System.Text.Json;

namespace Search.Contracts;

public static class Frames
{
    // Keep ordinary messages cheap and bound the number of retained large buffers per size.
    private const int LargeFrameThreshold = 85_000;
    private static readonly ArrayPool<byte> LargeFrames = ArrayPool<byte>.Create(Protocol.MaxFrameBytes, maxArraysPerBucket: 2);

    public static async Task WriteAsync<T>(Stream stream, T message, CancellationToken cancellationToken)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(message, Protocol.Json);
        if (payload.Length > Protocol.MaxFrameBytes) throw new InvalidDataException("消息过大，请缩小范围。");
        var header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, payload.Length);
        await stream.WriteAsync(header, cancellationToken);
        await stream.WriteAsync(payload, cancellationToken);
        await stream.FlushAsync(cancellationToken);
    }

    public static async Task<T> ReadAsync<T>(Stream stream, CancellationToken cancellationToken)
    {
        var header = new byte[4];
        await stream.ReadExactlyAsync(header, cancellationToken);
        var length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length is <= 0 or > Protocol.MaxFrameBytes) throw new InvalidDataException("消息长度无效。");
        var pool = length >= LargeFrameThreshold ? LargeFrames : null;
        var payload = pool?.Rent(length) ?? new byte[length];
        try
        {
            await stream.ReadExactlyAsync(payload.AsMemory(0, length), cancellationToken);
            return JsonSerializer.Deserialize<T>(payload.AsSpan(0, length), Protocol.Json) ?? throw new InvalidDataException("消息为空。");
        }
        finally { pool?.Return(payload, clearArray: true); }
    }
}
