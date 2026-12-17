using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Search.Client;

namespace Search.Cli;

// Identity verifier only. Startup and versioned exit are owned by separate CLI
// modules; verifying a peer never starts, stops or takes ownership of the Host.
internal sealed class CliPeerPin : IDisposable
{
    private readonly string expectedImage;
    private Process? peer;
    private FileStream? imageLease;
    private bool failed;

    internal CliPeerPin(string image) => expectedImage = LocalEndpoint.ValidateDataDirectory(image);
    internal bool MayStartBeforePinning => !failed && peer is null;
    internal bool PinnedProcessExited => peer is not null && peer.HasExited;
    internal int? PinnedExitCode => peer is not null && peer.HasExited ? peer.ExitCode : null;
    internal Task WaitForPinnedExitAsync(CancellationToken token) =>
        (peer ?? throw new IOException("尚未绑定Host进程。")).WaitForExitAsync(token);

    internal bool Verify(NamedPipeClientStream pipe)
    {
        if (failed) return false;
        try
        {
            if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var id)) return Fail();
            if (peer is not null) return !peer.HasExited && peer.Id == id || Fail();
            imageLease = new FileStream(expectedImage, FileMode.Open, FileAccess.Read, FileShare.Read);
            var candidate = Process.GetProcessById(checked((int)id));
            try
            {
                using var current = Process.GetCurrentProcess();
                var path = new StringBuilder(32768); var length = path.Capacity;
                if (candidate.HasExited || candidate.SessionId != current.SessionId ||
                    !QueryFullProcessImageName(candidate.SafeHandle, 0, path, ref length) ||
                    !StringComparer.OrdinalIgnoreCase.Equals(LocalEndpoint.ValidateDataDirectory(path.ToString()), expectedImage))
                { candidate.Dispose(); return Fail(); }
                // Case-sensitive Windows directories may contain two similarly
                // spelled paths. A case-folded string alone is not file identity.
                using var actualImage = new FileStream(path.ToString(), FileMode.Open, FileAccess.Read, FileShare.Read);
                if (!GetFileInformationByHandle(imageLease.SafeFileHandle, out var expected) ||
                    !GetFileInformationByHandle(actualImage.SafeFileHandle, out var actual) ||
                    expected.Volume != actual.Volume || expected.IndexHigh != actual.IndexHigh || expected.IndexLow != actual.IndexLow)
                { candidate.Dispose(); return Fail(); }
                peer = candidate;
                return !candidate.HasExited;
            }
            catch { candidate.Dispose(); throw; }
        }
        catch (Exception error) when (error is not OutOfMemoryException) { return Fail(); }
    }
    private bool Fail() { failed = true; return false; }
    public void Dispose() { failed = true; peer?.Dispose(); imageLease?.Dispose(); }
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint processId);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryFullProcessImageName(SafeProcessHandle process, uint flags, StringBuilder path, ref int size);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileInformation information);
    [StructLayout(LayoutKind.Sequential)]
    private struct FileInformation
    {
        internal uint Attributes;
        internal System.Runtime.InteropServices.ComTypes.FILETIME Created, Accessed, Written;
        internal uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }
}
