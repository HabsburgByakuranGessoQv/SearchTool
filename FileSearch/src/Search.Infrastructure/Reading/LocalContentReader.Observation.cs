using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Search.Contracts;

namespace Search.Infrastructure.Reading;

public sealed partial class LocalContentReader
{
    internal static bool TextIdentityConflicts(string? firstId, long? firstChange, string? lastId, long? lastChange) =>
        firstId is not null && lastId is not null && !string.Equals(firstId, lastId, StringComparison.Ordinal) ||
        firstChange is not null && lastChange is not null && firstChange != lastChange;

    private static TextSourceObservation ObserveOpenedText(FileStream file, SourceStamp stamp, ReadOnlySpan<byte> sample, Encoding encoding)
    {
        var identity = TextHandleIdentity.Read(file.SafeFileHandle);
        return new(stamp.Length, new DateTimeOffset(stamp.Modified), new DateTimeOffset(stamp.Created), sample.Length,
            Convert.ToHexString(SHA256.HashData(sample)), encoding.WebName, identity.FileIdentity, identity.ChangeTime);
    }

    private static bool? CompareObservedText(TextSourceObservation previous, TextSourceObservation current, string? prefixHash, bool stable, bool sampleAllAscii, TextHandleIdentity endIdentity, bool asciiObservation)
    {
        if (previous.Bytes != current.Bytes || previous.Modified != current.Modified || previous.Created != current.Created ||
            previous.FileIdentity is not null && current.FileIdentity is not null && previous.FileIdentity != current.FileIdentity ||
            previous.ChangeTime is not null && current.ChangeTime is not null && previous.ChangeTime != current.ChangeTime ||
            prefixHash is not null && !StringComparer.OrdinalIgnoreCase.Equals(previous.PrefixSha256, prefixHash))
            return true;
        if (asciiObservation)
        {
            if (!StringComparer.Ordinal.Equals(previous.Encoding, DeferredTextContract.AsciiOnlyObservation) ||
                previous.PrefixBytes != 65536 || !sampleAllAscii ||
                !StringComparer.OrdinalIgnoreCase.Equals(previous.PrefixSha256, current.PrefixSha256)) return null;
            if (previous.FileIdentity is null || previous.ChangeTime is null || current.FileIdentity is null ||
                current.ChangeTime is null || endIdentity.FileIdentity is null || endIdentity.ChangeTime is null ||
                current.FileIdentity != endIdentity.FileIdentity || current.ChangeTime != endIdentity.ChangeTime) return null;
        }
        else if (!StringComparer.OrdinalIgnoreCase.Equals(previous.Encoding, current.Encoding)) return null;
        if (!stable || prefixHash is null || previous.FileIdentity is not null && current.FileIdentity is null ||
            previous.ChangeTime is not null && current.ChangeTime is null)
            return null;
        // Agreement covers the previous observation only; it says nothing about the previously unread tail.
        return false;
    }

    private sealed class ObservedPrefixHash(long length) : IDisposable
    {
        private readonly IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        private long bytes;
        internal string? CompletedHash => bytes == length ? Convert.ToHexString(hash.GetCurrentHash()) : null;
        internal void Append(ReadOnlySpan<byte> value)
        {
            var count = (int)Math.Min(value.Length, length - bytes);
            if (count == 0) return;
            hash.AppendData(value[..count]);
            bytes += count;
        }
        public void Dispose() => hash.Dispose();
    }

    private sealed record TextHandleIdentity(string? FileIdentity, long? ChangeTime)
    {
        internal static TextHandleIdentity Read(SafeFileHandle handle)
        {
            // Both queries use the existing file handle; no volume/journal handle or privilege is requested.
            string? identity = null; long? changeTime = null;
            if (GetFileInformationByHandle(handle, out var information))
                identity = FormatFileIdentity(information.VolumeSerial, information.IndexHigh, information.IndexLow);
            if (GetFileInformationByHandleEx(handle, 0, out var basic, (uint)Marshal.SizeOf<FileBasicInformation>()) && basic.ChangeTime > 0)
                changeTime = basic.ChangeTime;
            return new(identity, changeTime);
        }

        private static string? FormatFileIdentity(uint volume, uint high, uint low) =>
            (high | low) == 0 || (high & low) == uint.MaxValue ? null : $"{volume:X8}:{high:X8}{low:X8}";

        [StructLayout(LayoutKind.Sequential)]
        private struct HandleInformation
        {
            public uint Attributes;
            public FILETIME CreationTime, AccessTime, WriteTime;
            public uint VolumeSerial, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
        }
        [StructLayout(LayoutKind.Sequential)]
        private struct FileBasicInformation
        {
            public long CreationTime, AccessTime, WriteTime, ChangeTime;
            public uint Attributes;
        }
        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out HandleInformation information);
        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int informationClass,
            out FileBasicInformation information, uint bufferSize);
    }
}
