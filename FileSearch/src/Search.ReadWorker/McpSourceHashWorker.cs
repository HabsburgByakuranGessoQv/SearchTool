using System.Security.Cryptography;
using System.IO.Pipes;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using Search.Contracts;

namespace Search.Worker;

// Handle-only worker for a future supervised read. This does not authorize an MCP
// request, verify the source scope, or make a digest stable after it is computed.
internal static class McpSourceHashWorker
{
    private const long MaximumBytes = 64L * 1024 * 1024;

    internal static int Run() => Run(Console.OpenStandardInput(), Console.OpenStandardOutput());

    internal static int RunPipe(string name)
    {
        const string prefix = "FileSearch-";
        if (!name.StartsWith(prefix, StringComparison.Ordinal) || !Guid.TryParseExact(name[prefix.Length..], "N", out _)) return 2;
        try
        {
            using var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
            pipe.Connect(10000);
            return Run(pipe, pipe);
        }
        catch (UnauthorizedAccessException) { return 11; }
        catch (TimeoutException) { return 12; }
        catch (IOException) { return 13; }
        catch (Exception error) when (error is not OutOfMemoryException) { return 14; }
    }

    private static int Run(Stream input, Stream output)
    {
        RpcRequest? request = null;
        try
        {
            request = Frames.ReadAsync<RpcRequest>(input, CancellationToken.None).GetAwaiter().GetResult();
            if (request.ProtocolVersion != Protocol.Version || request.Command != "hash" || request.RequestId is not { Length: 32 } ||
                !request.RequestId.All(Uri.IsHexDigit) || request.Payload.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException();
            var properties = request.Payload.EnumerateObject().ToArray();
            if (properties.Length != 2 || properties.Count(p => p.NameEquals("handle")) != 1 ||
                properties.Count(p => p.NameEquals("length")) != 1 ||
                !request.Payload.GetProperty("handle").TryGetInt64(out var raw) || raw <= 0 ||
                !request.Payload.GetProperty("length").TryGetInt64(out var expected) || expected < 0 || expected > MaximumBytes)
                throw new InvalidDataException();
            using var file = new SafeFileHandle(new IntPtr(raw), ownsHandle: true);
            using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[16384]; long offset = 0;
            try
            {
                while (offset < expected)
                {
                    var count = (int)Math.Min(buffer.Length, expected - offset);
                    var read = RandomAccess.Read(file, buffer.AsSpan(0, count), offset);
                    if (read == 0) throw new EndOfStreamException();
                    digest.AppendData(buffer, 0, read); offset += read;
                }
                if (RandomAccess.Read(file, buffer.AsSpan(0, 1), offset) != 0) throw new InvalidDataException();
                var result = JsonSerializer.SerializeToElement(new { length = offset, sha256 = Convert.ToHexString(digest.GetHashAndReset()) }, Protocol.Json);
                Frames.WriteAsync(output, new RpcResponse(request.RequestId, true, result), CancellationToken.None).GetAwaiter().GetResult();
                return 0;
            }
            finally { CryptographicOperations.ZeroMemory(buffer); }
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (request is not null)
            {
                try
                {
                    Frames.WriteAsync(output, new RpcResponse(request.RequestId, false,
                        JsonSerializer.SerializeToElement(new { }, Protocol.Json), "HashFailed", "文件内容无法核实。"), CancellationToken.None).GetAwaiter().GetResult();
                }
                catch (Exception replyError) when (replyError is not OutOfMemoryException) { }
            }
            return 1;
        }
    }
}
