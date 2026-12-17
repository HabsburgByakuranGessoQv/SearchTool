using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Search.Client;

public static class LocalEndpoint
{
    public static string DefaultDataDirectory => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FileSearch");
    public static string ValidateDataDirectory(string directory) => LocalPath.Validate(directory);

    public static string Name(string dataDirectory, string role = "core")
    {
        var identity = $"{CanonicalDirectory(dataDirectory)}|{Environment.UserDomainName}\\{Environment.UserName}|{Process.GetCurrentProcess().SessionId}|{role}";
        return "FileSearch-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)))[..32];
    }
    private static string CanonicalDirectory(string directory)
    {
        var full = ValidateDataDirectory(directory);
        if (!OperatingSystem.IsWindows()) return full;
        using var handle = CreateFile(full, 0, 7, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero);
        if (handle.IsInvalid) return full;
        return CanonicalName(handle) ?? full;
    }

    internal static string? CanonicalName(SafeFileHandle handle)
    {
        var buffer = new StringBuilder(32768);
        var length = GetFinalPathNameByHandle(handle, buffer, (uint)buffer.Capacity, 0);
        if (length == 0 || length >= buffer.Capacity) return null;
        var final = buffer.ToString();
        if (final.StartsWith(@"\\?\UNC\", StringComparison.Ordinal)) final = @"\\" + final[8..];
        else if (final.StartsWith(@"\\?\", StringComparison.Ordinal)) final = final[4..];
        return Path.TrimEndingDirectorySeparator(final);
    }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string name, uint access, uint sharing, IntPtr security, uint creation, uint flags, IntPtr template);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle file, StringBuilder path, uint capacity, uint flags);
}
