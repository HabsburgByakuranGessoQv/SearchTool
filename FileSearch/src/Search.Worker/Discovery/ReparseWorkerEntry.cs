using System.Runtime.InteropServices;

namespace Search.Infrastructure.Discovery;

internal static class ReparseWorkerEntry
{
    internal static int Run(string[] args)
    {
        if (!OperatingSystem.IsWindows() || args.Length != 3) return 2;
        try
        {
            var current = GetCurrentProcess();
            if (!IsProcessInJob(current, IntPtr.Zero, out var inJob) || !inJob ||
                !GetProcessMitigationPolicy(current, 13, out var policy, sizeof(uint)) ||
                (policy & 1) == 0 || (policy & 4) != 0) return 2;
            _ = ReparseWorkerPipe.Name(args[0]);
            if (!uint.TryParse(args[1], System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var parent) || parent == 0) return 2;
            _ = ReparseWorkerPipe.Name(args[2]);
            // Local-only pipe; no server-side impersonation privileges are lent to the parent.
            using var pipe = ReparseWorkerPipeSecurity.Connect(args[0]);
            ReparseWorkerPipe.VerifyServer(pipe, parent);
            ReparseWorkerFrames.Write(pipe, args[2], 0, "ready", new { });
            ReparseWorkerSession.Run(pipe, pipe, args[2]);
            return 0;
        }
        catch { return 1; } // Private pipe/exit status only; no user file paths on stdout/stderr.
    }
    [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsProcessInJob(IntPtr process, IntPtr job, [MarshalAs(UnmanagedType.Bool)] out bool inJob);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessMitigationPolicy(IntPtr process, int kind, out uint value, nuint size);
}
