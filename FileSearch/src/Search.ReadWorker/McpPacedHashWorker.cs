using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using Search.Contracts;

namespace Search.Worker;

// Diagnostic protocol: the parent admits each source read before the worker starts it.
// No content bytes are returned. This does not itself authorize a file or a client.
internal static class McpPacedHashWorker
{
    private const long MaximumBytes = 64L * 1024 * 1024;
    internal static int Run(string name)
    {
        const string prefix = "FileSearch-";
        if (!name.StartsWith(prefix, StringComparison.Ordinal) || !Guid.TryParseExact(name[prefix.Length..], "N", out _)) return 2;
        try
        {
            using var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
            pipe.Connect(10000);
            var begin = Read(pipe);
            if (!Valid(begin, "hashBegin") || begin.Payload.ValueKind != JsonValueKind.Object ||
                begin.Payload.EnumerateObject().Count() != 2 ||
                !begin.Payload.TryGetProperty("handle", out var handleValue) || !handleValue.TryGetInt64(out var raw) || raw <= 0 ||
                !begin.Payload.TryGetProperty("length", out var lengthValue) || !lengthValue.TryGetInt64(out var expected) || expected is < 0 or > MaximumBytes)
                throw new InvalidDataException();
            using var file = new SafeFileHandle(new IntPtr(raw), ownsHandle: true);
            using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[16384]; long offset = 0;
            try
            {
                Reply(pipe, begin.RequestId, new { ready = true });
                while (true)
                {
                    var next = Read(pipe);
                    if (!Valid(next, "hashNext") || next.RequestId != begin.RequestId || next.Payload.ValueKind != JsonValueKind.Object ||
                        next.Payload.EnumerateObject().Count() != 1 || !next.Payload.TryGetProperty("count", out var value) ||
                        !value.TryGetInt32(out var count) || count is < 1 or > 16384) throw new InvalidDataException();
                    var permitted = offset == expected ? 1 : (int)Math.Min(count, expected - offset);
                    var read = RandomAccess.Read(file, buffer.AsSpan(0, permitted), offset);
                    if (offset == expected)
                    {
                        if (read != 0) throw new InvalidDataException();
                        Reply(pipe, begin.RequestId, new { read = 0, sha256 = Convert.ToHexString(digest.GetHashAndReset()) });
                        return 0;
                    }
                    if (read == 0) throw new EndOfStreamException();
                    digest.AppendData(buffer, 0, read); offset += read;
                    Reply(pipe, begin.RequestId, new { read });
                }
            }
            finally { CryptographicOperations.ZeroMemory(buffer); }
        }
        catch (Exception error) when (error is not OutOfMemoryException) { return 1; }
    }
    private static RpcRequest Read(Stream pipe) => Frames.ReadAsync<RpcRequest>(pipe, CancellationToken.None).GetAwaiter().GetResult();
    private static bool Valid(RpcRequest request, string command) => request.ProtocolVersion == Protocol.Version && request.Command == command &&
        request.RequestId is { Length: 32 } && request.RequestId.All(Uri.IsHexDigit);
    private static void Reply<T>(Stream pipe, string id, T payload) =>
        Frames.WriteAsync(pipe, new RpcResponse(id, true, JsonSerializer.SerializeToElement(payload, Protocol.Json)), CancellationToken.None).GetAwaiter().GetResult();
}
