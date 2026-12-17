using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Search.Worker.Filters;

internal static class RestrictedFilterProcess
{
    internal static void Require()
    {
        if (!OperatingSystem.IsWindows() ||
            !IsProcessInJob(GetCurrentProcess(), IntPtr.Zero, out var assigned) || !assigned ||
            !OpenProcessToken(GetCurrentProcess(), 8, out var token))
            throw new UnauthorizedAccessException("IFilter只能在受监督受限进程内运行。");
        using (token)
        {
            var memory = Marshal.AllocHGlobal(65536);
            try
            {
                if (!GetTokenInformation(token, 29, memory, 65536, out var count) || count != sizeof(int) ||
                    Marshal.ReadInt32(memory) != 1)
                    throw new UnauthorizedAccessException("IFilter需要AppContainer隔离。");
                if (!GetTokenInformation(token, 30, memory, 65536, out count) || count < sizeof(int) ||
                    Marshal.ReadInt32(memory) != 0)
                    throw new UnauthorizedAccessException("IFilter不能带有网络或其他能力授权。");
            }
            finally { Marshal.FreeHGlobal(memory); }
        }
    }
    [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsProcessInJob(IntPtr process, IntPtr job, [MarshalAs(UnmanagedType.Bool)] out bool assigned);
    [DllImport("advapi32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(IntPtr process, uint access, out SafeAccessTokenHandle token);
    [DllImport("advapi32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(SafeAccessTokenHandle token, int information, IntPtr buffer, int length, out int returned);
}
