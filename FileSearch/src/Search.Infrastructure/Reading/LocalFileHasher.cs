using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;
using Search.Application;
using Search.Contracts;
using Search.Infrastructure.Files;

namespace Search.Infrastructure.Reading;

/// <summary>Hashes complete original bytes without decoding or opening a document parser.</summary>
public sealed class LocalFileHasher : IFileHasher
{
    private const int BufferBytes = 65536;
    private const uint ReadFlags = 0x00100000 | 0x00200000 | 0x40000000 | 0x08000000;
    private readonly ISourceReadLimiter sourceReads;

    public LocalFileHasher(ISourceReadLimiter? sourceReadLimiter = null) => sourceReads = sourceReadLimiter ?? SourceReadLimiter.Unlimited;

    public async Task<FileHashRead> ReadAsync(string path, FileHashAlgorithm[] algorithms, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(algorithms);
        if (algorithms.Length is < 1 or > 4) throw new ArgumentException("请选择一至四种文件校验方法。", nameof(algorithms));
        var selected = algorithms.ToArray();
        if (selected.Any(value => !Enum.IsDefined(value))) throw new ArgumentException("文件校验方法无效。", nameof(algorithms));
        // SHA256 always identifies the bytes; callers still match only the algorithms explicitly selected in the rule.
        selected = selected.Append(FileHashAlgorithm.Sha256).Distinct().Order().ToArray();
        path = ValidatePath(path);
        cancellationToken.ThrowIfCancellationRequested();
        using var handle = Open(path);
        var before = Inspect(handle);
        LocalSourcePathPolicy.ValidateEnumerated(path);
        var hashes = new List<IncrementalHash>(selected.Length);
        try
        {
            foreach (var algorithm in selected) hashes.Add(IncrementalHash.CreateHash(Name(algorithm)));
            var buffer = new byte[BufferBytes];
            long bytes = 0;
            await using var input = new FileStream(handle, FileAccess.Read, bufferSize: 1, isAsync: true);
            int read;
            while ((read = await sourceReads.ReadAsync(input, buffer, cancellationToken).ConfigureAwait(false)) != 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                bytes = checked(bytes + read);
                foreach (var hash in hashes) hash.AppendData(buffer, 0, read);
                SourceReadWaitContext.ReportProgress();
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (bytes != Length(before) || !SameSource(before, Inspect(handle))) throw Changed();
            // A stable open handle is insufficient if its path now names a different object.
            LocalSourcePathPolicy.ValidateEnumerated(path);
            using var currentPath = Open(path);
            if (!SameSource(before, Inspect(currentPath))) throw Changed();
            cancellationToken.ThrowIfCancellationRequested();
            var values = hashes.Select((hash, index) => new FileHashValue(selected[index], Convert.ToHexString(hash.GetHashAndReset()))).ToArray();
            cancellationToken.ThrowIfCancellationRequested();
            var fileTime = ((long)(uint)before.WriteTime.dwHighDateTime << 32) | (uint)before.WriteTime.dwLowDateTime;
            var identity = (before.IndexHigh | before.IndexLow) == 0 ||
                (before.IndexHigh & before.IndexLow) == uint.MaxValue ? null : new WordListFileIdentity(before.VolumeSerial, before.IndexHigh, before.IndexLow);
            return new(values, bytes, new DateTimeOffset(DateTime.FromFileTimeUtc(fileTime))) { FileIdentity = identity };
        }
        catch (CryptographicException error)
        {
            throw new IOException("文件校验方法暂不可用，本次未得到有效校验结果。", error);
        }
        finally
        {
            foreach (var hash in hashes) hash.Dispose();
        }
    }

    private static string ValidatePath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (path.Length > 32767 || path.Any(char.IsControl) || !Path.IsPathFullyQualified(path)) throw InvalidPath();
        for (var index = 0; index < path.Length; ++index)
        {
            if (!char.IsSurrogate(path[index])) continue;
            if (!char.IsHighSurrogate(path[index]) || index + 1 == path.Length || !char.IsLowSurrogate(path[++index])) throw InvalidPath();
        }
        var spelling = path.Replace('/', '\\');
        if (spelling.Length < 3 || !char.IsAsciiLetter(spelling[0]) || spelling[1] != ':' || spelling[2] != '\\' ||
            spelling[2..].Contains(':')) throw InvalidPath();
        foreach (var component in spelling[3..].Split('\\', StringSplitOptions.RemoveEmptyEntries))
        {
            var name = component.TrimEnd(' ', '.').Split('.')[0].TrimEnd(' ');
            if (name.Equals("CON", StringComparison.OrdinalIgnoreCase) || name.Equals("PRN", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("AUX", StringComparison.OrdinalIgnoreCase) || name.Equals("NUL", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("CONIN$", StringComparison.OrdinalIgnoreCase) || name.Equals("CONOUT$", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("CLOCK$", StringComparison.OrdinalIgnoreCase) || name.Length == 4 &&
                (name.StartsWith("COM", StringComparison.OrdinalIgnoreCase) || name.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)) &&
                (char.IsAsciiDigit(name[3]) || name[3] is '¹' or '²' or '³')) throw InvalidPath();
        }
        var full = LocalSourcePathPolicy.ValidateEnumerated(Path.GetFullPath(spelling));
        if ((File.GetAttributes(full) & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0) throw InvalidPath();
        return full;
    }

    private static HashAlgorithmName Name(FileHashAlgorithm value) => value switch
    {
        FileHashAlgorithm.Md5 => HashAlgorithmName.MD5,
        FileHashAlgorithm.Sha1 => HashAlgorithmName.SHA1,
        FileHashAlgorithm.Sha256 => HashAlgorithmName.SHA256,
        FileHashAlgorithm.Sha512 => HashAlgorithmName.SHA512,
        _ => throw new ArgumentException("文件校验方法无效。")
    };

    private static SafeFileHandle Open(string path)
    {
        // NO_RECALL | OPEN_REPARSE_POINT | OVERLAPPED | SEQUENTIAL_SCAN; deny writes and deletion.
        var handle = CreateFileW(@"\\?\" + path, 0x80000000, 1, 0, 3, ReadFlags, 0);
        if (!handle.IsInvalid) return handle;
        var error = Marshal.GetLastPInvokeError();
        handle.Dispose();
        throw FileError(error);
    }

    private static HandleInformation Inspect(SafeFileHandle handle)
    {
        if (GetFileType(handle) != 1) throw new IOException("只能校验本机普通文件。");
        if (!GetFileInformationByHandle(handle, out var info)) throw FileError(Marshal.GetLastPInvokeError());
        LocalSourcePathPolicy.RequireLocalContent((FileAttributes)info.Attributes);
        if (((FileAttributes)info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
            throw new IOException("不能校验文件夹、设备或链接。");
        return info;
    }

    private static long Length(HandleInformation info) => ((long)info.SizeHigh << 32) | info.SizeLow;
    private static bool SameSource(HandleInformation before, HandleInformation after) =>
        before.VolumeSerial == after.VolumeSerial && before.IndexHigh == after.IndexHigh && before.IndexLow == after.IndexLow &&
        before.SizeHigh == after.SizeHigh && before.SizeLow == after.SizeLow &&
        SameTime(before.CreationTime, after.CreationTime) && SameTime(before.WriteTime, after.WriteTime);
    private static bool SameTime(FILETIME left, FILETIME right) => left.dwHighDateTime == right.dwHighDateTime && left.dwLowDateTime == right.dwLowDateTime;
    private static ArgumentException InvalidPath() => new("请选择本机普通文件，不能使用设备、链接或其他数据流。");
    private static IOException FileError(int error) => new("无法完整读取文件，请检查文件、权限或占用情况。", new Win32Exception(error));
    private static IOException Changed() => new("读取时文件发生变化，本次未得到有效校验结果，请重新检查。");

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
