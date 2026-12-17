using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;
using Search.Application;
using Search.Contracts;
using Search.Infrastructure.Files;

namespace Search.Infrastructure.Reading;

/// <summary>Reads one bounded local text list under a read-only lease. It never scans document contents.</summary>
public sealed class LocalWordListReader : IWordListReader
{
    private const uint ReadFlags = 0x00100000 | 0x00200000 | 0x40000000 | 0x08000000; // NO_RECALL, OPEN_REPARSE_POINT, OVERLAPPED, SEQUENTIAL_SCAN.
    private readonly ISourceReadLimiter sourceReads;
    public LocalWordListReader(ISourceReadLimiter? sourceReadLimiter = null) => sourceReads = sourceReadLimiter ?? SourceReadLimiter.Unlimited;

    public Task<LoadedWordList> ReadAsync(WordListReference reference, WordListKind kind, CancellationToken cancellationToken) =>
        ReadCoreAsync(reference, kind, includeOriginal: false, cancellationToken);

    public Task<LoadedWordList> ReadOriginalAsync(WordListReference reference, CancellationToken cancellationToken) =>
        ReadCoreAsync(reference, WordListKind.Content, includeOriginal: true, cancellationToken);

    private async Task<LoadedWordList> ReadCoreAsync(WordListReference reference, WordListKind kind, bool includeOriginal,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        reference = WordListContract.CopyReference(reference);
        if (!Enum.IsDefined(kind)) throw new ArgumentException("请选择有效的词表用途。", nameof(kind));
        RejectDevices(reference.Path);
        var path = LocalSourcePathPolicy.ValidateEnumerated(reference.Path);
        var attributes = File.GetAttributes(path);
        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
            throw new IOException("请选择本机普通词表文件，不能使用文件夹或链接。");
        cancellationToken.ThrowIfCancellationRequested();
        using var handle = CreateFileW(@"\\?\" + path, 0x80000000, 1, 0, 3, ReadFlags, 0);
        if (handle.IsInvalid) throw FileError();
        var before = Inspect(handle);
        // OPEN_REPARSE_POINT checks the final entry; the shared policy also checks its directory ancestors.
        LocalSourcePathPolicy.ValidateEnumerated(path);
        var length = ((long)before.SizeHigh << 32) | before.SizeLow;
        if (length is < 1 or > WordListContract.MaximumBytes) throw new InvalidDataException("词表必须非空，且不能超过1 MB。");
        var bytes = new byte[(int)length];
        await using (var input = new FileStream(handle, FileAccess.Read, 16384, isAsync: true))
        {
            var offset = 0;
            while (offset < bytes.Length)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var read = await sourceReads.ReadAsync(input, bytes.AsMemory(offset, Math.Min(16384, bytes.Length - offset)), cancellationToken).ConfigureAwait(false);
                if (read == 0) throw Changed();
                offset += read;
                SourceReadWaitContext.ReportProgress();
            }
            if (await sourceReads.ReadAsync(input, new byte[1], cancellationToken).ConfigureAwait(false) != 0) throw Changed();
            cancellationToken.ThrowIfCancellationRequested();
            if (!SameSource(before, Inspect(handle))) throw Changed();
            LocalSourcePathPolicy.ValidateEnumerated(path);
            using var currentPath = CreateFileW(@"\\?\" + path, 0x80000000, 1, 0, 3, ReadFlags, 0);
            if (currentPath.IsInvalid) throw FileError();
            if (!SameSource(before, Inspect(currentPath))) throw Changed();
            cancellationToken.ThrowIfCancellationRequested();
        }
        cancellationToken.ThrowIfCancellationRequested();
        var (entries, encoding) = WordListText.Read(bytes, reference.Encoding, kind, cancellationToken);
        var hash = Convert.ToHexString(SHA256.HashData(bytes));
        var fileTime = ((long)(uint)before.WriteTime.dwHighDateTime << 32) | (uint)before.WriteTime.dwLowDateTime;
        var source = new WordListSnapshot
        {
            Path = reference.Path, Encoding = encoding, Bytes = bytes.Length, Sha256 = hash,
            Modified = new DateTimeOffset(DateTime.FromFileTimeUtc(fileTime)), LoadedAt = DateTimeOffset.UtcNow,
            Entries = entries.Length, ChangedSincePreview = reference.PreviewSha256 is not null &&
                !string.Equals(reference.PreviewSha256, hash, StringComparison.OrdinalIgnoreCase)
        };
        cancellationToken.ThrowIfCancellationRequested();
        var identity = (before.IndexHigh | before.IndexLow) == 0 ||
            (before.IndexHigh & before.IndexLow) == uint.MaxValue ? null : new WordListFileIdentity(before.VolumeSerial, before.IndexHigh, before.IndexLow);
        return new(entries, WordListContract.CopySnapshot(source, reference)) { OriginalBytes = includeOriginal ? bytes : null, FileIdentity = identity };
    }

    private static void RejectDevices(string path)
    {
        foreach (var component in path[3..].Split('\\', StringSplitOptions.RemoveEmptyEntries))
        {
            var name = component.TrimEnd(' ', '.').Split('.')[0].TrimEnd(' ');
            if (name.Equals("CON", StringComparison.OrdinalIgnoreCase) || name.Equals("PRN", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("AUX", StringComparison.OrdinalIgnoreCase) || name.Equals("NUL", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("CONIN$", StringComparison.OrdinalIgnoreCase) || name.Equals("CONOUT$", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("CLOCK$", StringComparison.OrdinalIgnoreCase) || name.Length == 4 &&
                (name.StartsWith("COM", StringComparison.OrdinalIgnoreCase) || name.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)) &&
                (char.IsAsciiDigit(name[3]) || name[3] is '¹' or '²' or '³'))
                throw new ArgumentException("词表必须是本机普通文件，不能使用设备名称。");
        }
    }

    private static HandleInformation Inspect(SafeFileHandle handle)
    {
        if (GetFileType(handle) != 1 || !GetFileInformationByHandle(handle, out var info)) throw FileError();
        LocalSourcePathPolicy.RequireLocalContent((FileAttributes)info.Attributes);
        if (((FileAttributes)info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
            throw new IOException("词表必须是本机普通文件，不能使用设备、文件夹或链接。");
        return info;
    }

    private static bool SameSource(HandleInformation first, HandleInformation second) =>
        first.VolumeSerial == second.VolumeSerial && first.IndexHigh == second.IndexHigh && first.IndexLow == second.IndexLow &&
        first.SizeHigh == second.SizeHigh && first.SizeLow == second.SizeLow &&
        first.CreationTime.dwHighDateTime == second.CreationTime.dwHighDateTime && first.CreationTime.dwLowDateTime == second.CreationTime.dwLowDateTime &&
        first.WriteTime.dwHighDateTime == second.WriteTime.dwHighDateTime && first.WriteTime.dwLowDateTime == second.WriteTime.dwLowDateTime;

    private static IOException FileError() => new("词表文件无法读取，请检查文件是否存在、权限或是否被其他程序占用。", new Win32Exception(Marshal.GetLastPInvokeError()));
    private static IOException Changed() => new("读取时词表发生变化，请重新选择后再试。");

    [StructLayout(LayoutKind.Sequential)]
    private struct HandleInformation
    {
        public uint Attributes;
        public FILETIME CreationTime, AccessTime, WriteTime;
        public uint VolumeSerial, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint sharing, nint security, uint creation, uint flags, nint template);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint GetFileType(SafeFileHandle handle);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out HandleInformation info);
}
