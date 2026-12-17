using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace Search.Infrastructure.Discovery;

internal sealed partial class ReparseSourceLease
{
    private int directoryPages, directoryEntries;
    private bool directoryEnded, directoryFailed;

    /// <summary>Child-only synchronous operation; parent supervision must cover the entire call.</summary>
    internal ReparseDirectoryEntry[]? ReadDirectoryPage(CancellationToken token)
    {
        lock (gate)
        {
            if (disposed || snapshot is not null || fileIdentity is not null || directoryFailed)
                throw new IOException("目录租约无效或已失败，不能继续枚举。");
            token.ThrowIfCancellationRequested();
            if (directoryEnded) return null;
            var buffer = new byte[ReparseDirectoryPage.BufferBytes];
            try
            {
                Verify();
                if (directoryPages >= 4096) throw new IOException("链接目录分页预算已用尽，发现未完成。");
                var kind = directoryPages++ == 0 ? 20 : 19;
                var success = GetDirectoryInformation(handles[^1], kind, buffer, (uint)buffer.Length);
                var error = success ? 0 : Marshal.GetLastWin32Error();
                token.ThrowIfCancellationRequested(); Verify();
                if (!success)
                {
                    if (error == 18) { directoryEnded = true; return null; } // ERROR_NO_MORE_FILES only
                    throw new IOException("无法完整枚举固定目录，未回退到路径枚举。", new System.ComponentModel.Win32Exception(error));
                }
                var entries = ReparseDirectoryPage.Decode(buffer);
                if (entries.Length > 65536 - directoryEntries) throw new IOException("链接目录条目预算已用尽，发现未完成。");
                directoryEntries += entries.Length;
                return entries;
            }
            catch { directoryFailed = true; throw; }
            finally { CryptographicOperations.ZeroMemory(buffer); }
        }
    }

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDirectoryInformation(SafeFileHandle handle, int informationClass,
        [Out] byte[] buffer, uint bufferSize);
}
