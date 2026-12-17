using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace Search.Infrastructure.Discovery;

internal static class ReparseWorkerPipe
{
    internal static string Name(string token)
    {
        if (token is not { Length: 32 } || !token.All(char.IsAsciiHexDigit)) throw new ArgumentException("私有通道标识无效。");
        return "filesearch-link-" + token;
    }

    internal static NamedPipeServerStream Create(string token) => ReparseWorkerPipeSecurity.Create(token);

    internal static void ValidateReady(ReadOnlySpan<byte> bytes, string session)
    {
        if (bytes.Length is < 2 or > 1024) throw ReparseWorkerFrames.Invalid();
        using var document = JsonDocument.Parse(bytes.ToArray(), new JsonDocumentOptions { MaxDepth = 2 });
        var root = document.RootElement;
        ReparseWorkerFrames.Shape(root, "Version", "Session", "Sequence", "State", "Payload");
        if (root.GetProperty("Version").GetInt32() != 1 || root.GetProperty("Session").GetString() != session ||
            root.GetProperty("Sequence").GetInt32() != 0 || root.GetProperty("State").GetString() != "ready")
            throw ReparseWorkerFrames.Invalid();
        ReparseWorkerFrames.Shape(root.GetProperty("Payload"));
    }

    internal static void VerifyServer(NamedPipeClientStream pipe, uint expectedParent)
    {
        if (expectedParent == 0 || !GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var peer) || peer != expectedParent)
            throw new IOException("链接读取通道父进程身份不一致。");
    }

    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint processId);
}
