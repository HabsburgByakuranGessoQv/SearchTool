using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using Search.Contracts;

namespace Search.Worker;

// Prototype: only strict UTF-8, on a parent-provided file handle. The caller
// admits every read and must separately verify scope, output and process exit.
internal static class McpPacedTextWorker
{
    internal static int Run(string name)
    {
        const string prefix = "FileSearch-";
        if (!name.StartsWith(prefix, StringComparison.Ordinal) || !Guid.TryParseExact(name[prefix.Length..], "N", out _)) return 2;
        try
        {
            using var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous); pipe.Connect(10000);
            var begin = Read(pipe);
            if (!Valid(begin, "textBegin") || begin.Payload.ValueKind != JsonValueKind.Object || begin.Payload.EnumerateObject().Count() != 5 ||
                !begin.Payload.TryGetProperty("handle", out var h) || !h.TryGetInt64(out var raw) || raw <= 0 ||
                !begin.Payload.TryGetProperty("length", out var l) || !l.TryGetInt64(out var expected) || expected is < 0 or > 64L * 1024 * 1024 ||
                !begin.Payload.TryGetProperty("offset", out var o) || !o.TryGetInt64(out var offset) || offset < 0 ||
                !begin.Payload.TryGetProperty("characters", out var c) || !c.TryGetInt32(out var count) || count is < 1 or > 65536 ||
                !begin.Payload.TryGetProperty("sha256", out var hash) || hash.ValueKind != JsonValueKind.String ||
                hash.GetString() is not { Length: 64 } expectedHash || !expectedHash.All(Uri.IsHexDigit)) throw new InvalidDataException();
            using var file = new SafeFileHandle(new IntPtr(raw), ownsHandle: true);
            using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var slice = new McpUtf8Slice(offset, count); var buffer = new byte[16384]; long position = 0;
            try
            {
                Reply(pipe, begin.RequestId, new { ready = true });
                while (true)
                {
                    var next = Read(pipe);
                    if (!Valid(next, "textNext") || next.RequestId != begin.RequestId || next.Payload.ValueKind != JsonValueKind.Object ||
                        next.Payload.EnumerateObject().Count() != 1 || !next.Payload.TryGetProperty("count", out var requested) ||
                        !requested.TryGetInt32(out var admitted) || admitted is < 1 or > 16384) throw new InvalidDataException();
                    var permitted = position == expected ? 1 : (int)Math.Min(admitted, expected - position);
                    var read = RandomAccess.Read(file, buffer.AsSpan(0, permitted), position);
                    if (position == expected)
                    {
                        if (read != 0) throw new InvalidDataException();
                        slice.Append([], true);
                        var actual = digest.GetHashAndReset(); var expectedBytes = Convert.FromHexString(expectedHash);
                        string verifiedHash;
                        try { if (!CryptographicOperations.FixedTimeEquals(actual, expectedBytes)) throw new InvalidDataException(); verifiedHash = Convert.ToHexString(actual); }
                        finally { CryptographicOperations.ZeroMemory(actual); CryptographicOperations.ZeroMemory(expectedBytes); }
                        var result = slice.Result(); Reply(pipe, begin.RequestId, new { read = 0, sha256 = verifiedHash, text = result.Text, hasMore = result.HasMore }); return 0;
                    }
                    if (read == 0) throw new EndOfStreamException();
                    digest.AppendData(buffer, 0, read); slice.Append(buffer.AsSpan(0, read), false); position += read;
                    CryptographicOperations.ZeroMemory(buffer.AsSpan(0, read)); Reply(pipe, begin.RequestId, new { read });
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
