using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace Search.CoreHost;

[SupportedOSPlatform("windows")]
internal static class LocalHostPipe
{
    private const uint Duplex = 0x00000003;
    private const uint Overlapped = 0x40000000;
    private const uint FirstInstance = 0x00080000;
    private const uint RejectRemoteClients = 0x00000008;

    internal static NamedPipeServerStream Create(string name, bool firstInstance)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        if (name.Length > 240 || name.IndexOfAny(['\\', '/', ':', '\0']) >= 0 ||
            name.Equals("anonymous", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Invalid pipe name.", nameof(name));

        using var identity = WindowsIdentity.GetCurrent();
        var owner = identity.Owner ?? throw new InvalidOperationException("Current owner is unavailable.");
        var user = identity.User ?? throw new InvalidOperationException("Current user is unavailable.");
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(user, PipeAccessRights.FullControl, AccessControlType.Allow));
        // CurrentUserOnly clients compare the server owner with their token owner.
        security.SetOwner(owner);
        var descriptor = security.GetSecurityDescriptorBinaryForm();
        var pinned = GCHandle.Alloc(descriptor, GCHandleType.Pinned);
        try
        {
            var attributes = new SecurityAttributes
            {
                Length = (uint)Marshal.SizeOf<SecurityAttributes>(),
                SecurityDescriptor = pinned.AddrOfPinnedObject(),
                InheritHandle = 0
            };
            var flags = Duplex | Overlapped | (firstInstance ? FirstInstance : 0);
            var handle = CreateNamedPipeW(@"\\.\pipe\" + name, flags, RejectRemoteClients,
                16, 0, 0, 0, ref attributes);
            if (handle.IsInvalid)
            {
                var error = Marshal.GetLastPInvokeError();
                handle.Dispose();
                throw ErrorFromCode(error);
            }
            try { return new NamedPipeServerStream(PipeDirection.InOut, true, false, handle); }
            catch { handle.Dispose(); throw; }
        }
        finally { pinned.Free(); }
    }

    private static Exception ErrorFromCode(int error)
    {
        var message = new Win32Exception(error).Message;
        return error switch
        {
            2 => new FileNotFoundException(message),
            3 => new DirectoryNotFoundException(message),
            5 => new UnauthorizedAccessException(message),
            206 => new PathTooLongException(message),
            995 => new OperationCanceledException(),
            _ => new IOException(message, (error & unchecked((int)0xffff0000)) != 0
                ? error : unchecked((int)(0x80070000u | (uint)error)))
        };
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        public uint Length;
        public IntPtr SecurityDescriptor;
        public int InheritHandle;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern SafePipeHandle CreateNamedPipeW(string name, uint openMode, uint pipeMode,
        uint maxInstances, uint outBufferSize, uint inBufferSize, uint defaultTimeout, ref SecurityAttributes attributes);
}
