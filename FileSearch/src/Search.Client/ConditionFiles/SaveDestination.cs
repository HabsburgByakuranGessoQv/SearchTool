using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Search.Client;

namespace Search.Client.ConditionFiles;

internal sealed record SaveDestination(string Path, bool OverwriteConfirmed, SaveTargetStamp? ConfirmedTarget = null);
internal readonly record struct SaveTargetStamp(uint Volume, uint IndexHigh, uint IndexLow,
    uint SizeHigh, uint SizeLow, int WriteHigh, int WriteLow, long ChangeTime);

internal static class SaveTargetApproval
{
    internal static SaveDestination? Choose(string path, Func<string, bool> confirm) => Choose(path, confirm, Observe);

    internal static SaveDestination? Choose(string path, Func<string, bool> confirm, Func<string, SaveTargetStamp?> observe)
    {
        ArgumentNullException.ThrowIfNull(confirm);
        ArgumentNullException.ThrowIfNull(observe);
        path = LocalPath.Validate(ShellClient.ValidatePath(path));
        var target = observe(path);
        if (target is not null && !confirm(path)) return null;
        return new(path, target is not null, target);
    }

    internal static void Validate(SaveDestination destination)
    {
        if (destination.OverwriteConfirmed != (destination.ConfirmedTarget is not null) ||
            Observe(destination.Path) != destination.ConfirmedTarget)
            throw new IOException("目标文件已变化，请重新选择并确认保存位置。");
    }

    internal static SaveTargetStamp? Observe(string path)
    {
        path = LocalPath.Validate(ShellClient.ValidatePath(path));
        using var file = CreateFileW(@"\\?\" + path, 0x80, 7, IntPtr.Zero, 3, 0x00200000, IntPtr.Zero);
        if (file.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error();
            if (error == 2) return null;
            throw new IOException("无法确认目标文件，请检查位置和权限。", new Win32Exception(error));
        }
        return ObserveHandle(file);
    }

    internal static bool HasSingleLink(SafeFileHandle file)
    {
        if (!GetFileInformationByHandle(file, out var info))
            throw new IOException("无法确认临时文件链接，请保留文件。", new Win32Exception(Marshal.GetLastWin32Error()));
        return info.Links == 1;
    }

    internal static SaveTargetStamp ObserveHandle(SafeFileHandle file)
    {
        if (!GetFileInformationByHandle(file, out var info) || (info.IndexHigh == 0 && info.IndexLow == 0) ||
            ((FileAttributes)info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
            throw new IOException("无法确认目标文件，请选择普通文件。");
        if (!GetFileInformationByHandleEx(file, 0, out var basic, (uint)Marshal.SizeOf<FileBasicInformation>()))
            throw new IOException("无法确认目标文件是否变化，请检查位置和权限。", new Win32Exception(Marshal.GetLastWin32Error()));
        return new(info.VolumeSerial, info.IndexHigh, info.IndexLow, info.SizeHigh, info.SizeLow,
            info.WriteTime.dwHighDateTime, info.WriteTime.dwLowDateTime, basic.ChangeTime);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInformation
    {
        public uint Attributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime, AccessTime, WriteTime;
        public uint VolumeSerial, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct FileBasicInformation
    {
        public long CreationTime, LastAccessTime, LastWriteTime, ChangeTime;
        public uint Attributes;
    }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security,
        uint creation, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileInformation info);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int kind, out FileBasicInformation info, uint size);
}
