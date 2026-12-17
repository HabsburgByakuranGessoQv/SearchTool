using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace Search.Infrastructure.Discovery;

internal static class ReparseWorkerPipeSecurity
{
    // Specific read/write/metadata/synchronize rights, deliberately NOT FILE_CREATE_PIPE_INSTANCE (0x4).
    internal const int ClientAccess = 0x0012019b;

    internal static NamedPipeServerStream Create(string token)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var name = @"\\.\pipe\" + ReparseWorkerPipe.Name(token);
        using var identity = WindowsIdentity.GetCurrent(TokenAccessLevels.Query);
        var user = identity.User ?? throw Failure();
        var logon = GetLogonSid(identity.AccessToken);
        var descriptor = "O:" + user.Value + "D:P(A;;0x0012019b;;;" + logon.Value + ")";
        if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(descriptor, 1, out var security, out _)) throw Failure();
        SafePipeHandle? handle = null;
        try
        {
            var attributes = new SecurityAttributes { Size = Marshal.SizeOf<SecurityAttributes>(), Descriptor = security, Inherit = false };
            // Duplex includes READ_CONTROL. Only pipe flags belong in the open mode.
            handle = CreateNamedPipeW(name, 0x40080003, 0x8, 1, 4096, 4096, 5000, ref attributes);
            if (handle.IsInvalid) throw Failure();
            VerifyDescriptor(handle, user, logon);
            var pipe = new NamedPipeServerStream(PipeDirection.InOut, true, false, handle);
            handle = null; return pipe;
        }
        finally { handle?.Dispose(); _ = LocalFree(security); }
    }

    private static SecurityIdentifier GetLogonSid(SafeAccessTokenHandle token)
    {
        // WindowsIdentity.Groups filters out logon SIDs. TokenLogonSid returns the login-specific group.
        const int tokenLogonSid = 28;
        const uint logonAttributes = 0xc0000000;
        var headerSize = Marshal.SizeOf<SingleTokenGroup>();
        var size = headerSize + SecurityIdentifier.MaxBinaryLength;
        var memory = Marshal.AllocHGlobal(size);
        try
        {
            if (!GetTokenInformation(token, tokenLogonSid, memory, size, out var used) ||
                used < headerSize || used > size) throw Failure();
            var group = Marshal.PtrToStructure<SingleTokenGroup>(memory);
            if (group.Count != 1 || (group.Attributes & logonAttributes) != logonAttributes ||
                group.Sid == IntPtr.Zero) throw Failure();
            var sid = new SecurityIdentifier(group.Sid);
            return sid.IsWellKnown(WellKnownSidType.LogonIdsSid) ? sid : throw Failure();
        }
        finally { Marshal.FreeHGlobal(memory); }
    }

    internal static NamedPipeClientStream Connect(string token)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var name = @"\\.\pipe\" + ReparseWorkerPipe.Name(token);
        // Exact endpoint already created by parent. Busy/precreated endpoint is a failure, not a retry or fallback.
        // OVERLAPPED + SECURITY_SQOS_PRESENT/SECURITY_ANONYMOUS: server cannot impersonate this client.
        var handle = CreateFileW(name, ClientAccess, 0, IntPtr.Zero, 3, 0x40100000, IntPtr.Zero);
        try
        {
            if (handle.IsInvalid) throw Failure();
            var pipe = new NamedPipeClientStream(PipeDirection.InOut, true, true, handle);
            handle = null!; return pipe;
        }
        finally { handle?.Dispose(); }
    }

    private static void VerifyDescriptor(SafePipeHandle handle, SecurityIdentifier user, SecurityIdentifier logon)
    {
        if (GetSecurityInfo(handle, 1, 1 | 4, out _, out _, out _, out _, out var descriptor) != 0) throw Failure();
        try
        {
            var length = GetSecurityDescriptorLength(descriptor);
            if (length is < 20 or > 4096) throw Failure();
            var bytes = new byte[(int)length]; Marshal.Copy(descriptor, bytes, 0, bytes.Length);
            var actual = new RawSecurityDescriptor(bytes, 0);
            if (!ValidDescriptor(actual, user, logon)) throw Failure();
        }
        finally { _ = LocalFree(descriptor); }
    }

    internal static bool ValidDescriptor(RawSecurityDescriptor actual, SecurityIdentifier user, SecurityIdentifier logon) =>
        actual.Owner == user && (actual.ControlFlags & ControlFlags.DiscretionaryAclProtected) != 0 &&
        actual.DiscretionaryAcl is { Count: 1 } acl && acl[0] is CommonAce
        { AceQualifier: AceQualifier.AccessAllowed, AceFlags: AceFlags.None, IsCallback: false } ace &&
        ace.SecurityIdentifier == logon && ace.AccessMask == ClientAccess;

    private static IOException Failure() => new("链接私有通道安全边界无法确认，未连接或读取来源。");
    [StructLayout(LayoutKind.Sequential)] private struct SingleTokenGroup
    { public uint Count; public IntPtr Sid; public uint Attributes; }
    [StructLayout(LayoutKind.Sequential)] private struct SecurityAttributes
    { public int Size; public IntPtr Descriptor; [MarshalAs(UnmanagedType.Bool)] public bool Inherit; }
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(string text, uint revision, out IntPtr descriptor, out uint size);
    [DllImport("advapi32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(SafeAccessTokenHandle token, int kind, IntPtr buffer, int size, out int used);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafePipeHandle CreateNamedPipeW(string name, uint openMode, uint pipeMode, uint instances,
        uint outputSize, uint inputSize, uint timeout, ref SecurityAttributes security);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafePipeHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern uint GetSecurityInfo(SafePipeHandle handle, int type, uint information,
        out IntPtr owner, out IntPtr group, out IntPtr dacl, out IntPtr sacl, out IntPtr descriptor);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern uint GetSecurityDescriptorLength(IntPtr descriptor);
    [DllImport("kernel32.dll")] private static extern IntPtr LocalFree(IntPtr memory);
}
