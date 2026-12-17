using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Search.Contracts;

namespace Search.Application;

/// <summary>One run's temporary candidate stream. It never owns source files or result facts.</summary>
internal sealed class CandidateSpool : IAsyncDisposable
{
    private static ReadOnlySpan<byte> Magic => "FSCAND05"u8;
    private readonly FileStream stream;
    private readonly byte[] buffer = new byte[8192];
    private bool sealedForReading, disposed;
    private long sealedLength;
    internal string FilePath { get; }
    internal long Count { get; private set; }

    internal bool IsOwnedPath(string path)
    {
        if (!string.Equals(Path.GetFileName(path), Path.GetFileName(FilePath), StringComparison.OrdinalIgnoreCase)) return false;
        if (!OperatingSystem.IsWindows()) return string.Equals(Path.GetFullPath(path), FilePath, StringComparison.Ordinal);
        using var candidate = CreateFileW(path, 0, 7, IntPtr.Zero, 3, 0x00200000, IntPtr.Zero);
        if (candidate.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error();
            if (error is 2 or 3) return false;
            throw new CandidateSpoolIdentityException();
        }
        if (!GetFileInformationByHandleEx(stream.SafeFileHandle, 18, out var own, 24) ||
            !GetFileInformationByHandleEx(candidate, 18, out var other, 24) || !own.Valid || !other.Valid)
            throw new CandidateSpoolIdentityException();
        return own.Volume == other.Volume && own.Low == other.Low && own.High == other.High;
    }

    internal CandidateSpool(string? directory = null)
    {
        var root = LocalDirectory(directory ?? Path.GetTempPath());
        Directory.CreateDirectory(root);
        _ = LocalDirectory(root);
        FilePath = Path.Combine(root, Guid.NewGuid().ToString("N") + ".candidates");
        stream = new FileStream(FilePath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 65536,
            FileOptions.Asynchronous | FileOptions.SequentialScan | FileOptions.DeleteOnClose);
        try { stream.Write(Magic); }
        catch (Exception error)
        {
            try { stream.Dispose(); }
            catch (Exception cleanup) { error.Data["CandidateSpoolCleanupFailure"] = cleanup; }
            throw;
        }
    }

    internal async ValueTask AppendAsync(DiscoveredResource resource, CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (sealedForReading) throw new InvalidOperationException("候选清单已经开始检查。");
        ArgumentNullException.ThrowIfNull(resource);
        ArgumentNullException.ThrowIfNull(resource.Path);
        if (resource.FailureKind is { } failure && (!Enum.IsDefined(failure) || resource.Error is null || resource.Excluded))
            throw new ArgumentException("候选读取原因无效。", nameof(resource));
        if (resource.MailCandidate && (resource.IsDirectory || resource.ArchiveCandidate || resource.ArchiveMember is not null || resource.ArchiveBatch is not null || resource.MailBatch is not null))
            throw new ArgumentException("邮件候选无效。", nameof(resource));
        if (resource.ArchiveCandidate && resource.IsDirectory) throw new ArgumentException("压缩包候选不能是文件夹。", nameof(resource));
        ArchiveMemberReference? member = null;
        if (resource.ArchiveMember is not null)
        {
            member = ArchiveMemberContract.Copy(resource.ArchiveMember);
            if (resource.IsDirectory || resource.ArchiveCandidate || resource.Path != member.ContainerPath || resource.Size != member.UncompressedSize)
                throw new ArgumentException("压缩包成员候选无效。", nameof(resource));
        }
        var mail = resource.MailAttachment is null ? null : MailAttachmentContract.Copy(resource.MailAttachment);
        if (mail is not null && (resource.IsDirectory || resource.MailCandidate || resource.ArchiveCandidate || resource.ArchiveMember is not null ||
            resource.ArchiveBatch is not null || resource.Path != mail.MessagePath || resource.Size != mail.DecodedSize))
            throw new ArgumentException("邮件附件候选无效。", nameof(resource));
        var batch = resource.ArchiveBatch is null ? null : ScopedArchiveBatch.Copy(resource);
        var mailBatch = resource.MailBatch is null ? null : ScopedMailBatch.Copy(resource);
        token.ThrowIfCancellationRequested();
        BinaryPrimitives.WriteInt64LittleEndian(buffer, resource.Size);
        BinaryPrimitives.WriteInt64LittleEndian(buffer.AsSpan(8), resource.Modified.Ticks);
        BinaryPrimitives.WriteInt16LittleEndian(buffer.AsSpan(16), checked((short)resource.Modified.Offset.TotalMinutes));
        buffer[18] = (byte)((resource.Excluded ? 1 : 0) | (resource.IsDirectory ? 2 : 0) | (resource.ArchiveCandidate ? 4 : 0) | (member is not null ? 8 : 0) | (batch is not null ? 16 : 0) | (resource.MailCandidate ? 32 : 0) | (mail is not null ? 64 : 0) | (mailBatch is not null ? 128 : 0));
        await stream.WriteAsync(buffer.AsMemory(0, 19), token).ConfigureAwait(false);
        BinaryPrimitives.WriteInt64LittleEndian(buffer, resource.CreatedUtc is { } created ? created.UtcTicks + 1 : 0);
        BinaryPrimitives.WriteInt64LittleEndian(buffer.AsSpan(8), resource.AccessedUtc is { } accessed ? accessed.UtcTicks + 1 : 0);
        buffer[16] = resource.FailureKind is { } failureKind ? (byte)failureKind : (byte)0;
        await stream.WriteAsync(buffer.AsMemory(0, 17), token).ConfigureAwait(false);
        await WriteStringAsync(resource.Path, token).ConfigureAwait(false);
        await WriteStringAsync(resource.Error, token).ConfigureAwait(false);
        if (member is not null)
        {
            BinaryPrimitives.WriteInt32LittleEndian(buffer, EncodeArchiveIndex(member.EntryIndex, member.Route));
            await stream.WriteAsync(buffer.AsMemory(0, 4), token).ConfigureAwait(false);
            await WriteStringAsync(member.ContainerSha256, token).ConfigureAwait(false);
            await WriteStringAsync(member.EntryName, token).ConfigureAwait(false);
        }
        if (mail is not null)
        {
            BinaryPrimitives.WriteInt32LittleEndian(buffer, mail.PartIndex);
            await stream.WriteAsync(buffer.AsMemory(0, 4), token).ConfigureAwait(false);
            await WriteStringAsync(mail.MessageSha256, token).ConfigureAwait(false);
            await WriteStringAsync(mail.Name, token).ConfigureAwait(false);
        }
        if (batch is not null)
        {
            BinaryPrimitives.WriteInt32LittleEndian(buffer, batch.Length);
            await stream.WriteAsync(buffer.AsMemory(0, 4), token).ConfigureAwait(false);
            foreach (var item in batch)
            {
                BinaryPrimitives.WriteInt32LittleEndian(buffer, EncodeArchiveIndex(item.Member.EntryIndex, item.Member.Route));
                BinaryPrimitives.WriteInt64LittleEndian(buffer.AsSpan(4), item.Member.UncompressedSize);
                BinaryPrimitives.WriteInt64LittleEndian(buffer.AsSpan(12), item.Modified.Ticks);
                BinaryPrimitives.WriteInt16LittleEndian(buffer.AsSpan(20), checked((short)item.Modified.Offset.TotalMinutes));
                BinaryPrimitives.WriteInt64LittleEndian(buffer.AsSpan(22), item.CreatedUtc is { } batchCreated ? batchCreated.UtcTicks + 1 : 0);
                BinaryPrimitives.WriteInt64LittleEndian(buffer.AsSpan(30), item.AccessedUtc is { } batchAccessed ? batchAccessed.UtcTicks + 1 : 0);
                await stream.WriteAsync(buffer.AsMemory(0, 38), token).ConfigureAwait(false);
                await WriteStringAsync(item.Member.ContainerSha256, token).ConfigureAwait(false);
                await WriteStringAsync(item.Member.EntryName, token).ConfigureAwait(false);
            }
        }
        if (mailBatch is not null)
        {
            BinaryPrimitives.WriteInt32LittleEndian(buffer, mailBatch.Length);
            await stream.WriteAsync(buffer.AsMemory(0, 4), token).ConfigureAwait(false);
            foreach (var attachment in mailBatch)
            {
                BinaryPrimitives.WriteInt32LittleEndian(buffer, attachment.PartIndex);
                BinaryPrimitives.WriteInt64LittleEndian(buffer.AsSpan(4), attachment.DecodedSize);
                await stream.WriteAsync(buffer.AsMemory(0, 12), token).ConfigureAwait(false);
                await WriteStringAsync(attachment.MessageSha256, token).ConfigureAwait(false);
                await WriteStringAsync(attachment.Name, token).ConfigureAwait(false);
            }
        }
        Count = checked(Count + 1);
    }

    internal async ValueTask SealAsync(CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (sealedForReading) throw new InvalidOperationException("候选清单已经完成。");
        await stream.FlushAsync(token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        sealedLength = stream.Length;
        stream.Position = 0;
        await stream.ReadExactlyAsync(buffer.AsMemory(0, 8), token).ConfigureAwait(false);
        if (!buffer.AsSpan(0, 8).SequenceEqual(Magic)) throw Invalid();
        sealedForReading = true;
    }

    internal async IAsyncEnumerable<DiscoveredResource> ReadAllAsync([EnumeratorCancellation] CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (!sealedForReading) throw new InvalidOperationException("文件列表尚未收集完成。");
        for (long index = 0; index < Count; index++)
        {
            token.ThrowIfCancellationRequested();
            await stream.ReadExactlyAsync(buffer.AsMemory(0, 19), token).ConfigureAwait(false);
            var size = BinaryPrimitives.ReadInt64LittleEndian(buffer);
            var ticks = BinaryPrimitives.ReadInt64LittleEndian(buffer.AsSpan(8));
            var offset = BinaryPrimitives.ReadInt16LittleEndian(buffer.AsSpan(16));
            var flags = buffer[18];
            if (offset is < -840 or > 840 || (flags & 6) == 6 ||
                (flags & 8) != 0 && (flags & 6) != 0 || (flags & 16) != 0 && (flags & 15) != 0 || (flags & 32) != 0 && (flags & 94) != 0 || (flags & 64) != 0 && (flags & 62) != 0 || (flags & 128) != 0 && (flags & 127) != 0) throw Invalid();
            DateTimeOffset modified;
            try { modified = new(ticks, TimeSpan.FromMinutes(offset)); }
            catch (ArgumentException error) { throw new InvalidDataException("候选清单中的文件日期无效。", error); }
            await stream.ReadExactlyAsync(buffer.AsMemory(0, 17), token).ConfigureAwait(false);
            var createdTicks = BinaryPrimitives.ReadInt64LittleEndian(buffer);
            var accessedTicks = BinaryPrimitives.ReadInt64LittleEndian(buffer.AsSpan(8));
            var failureByte = buffer[16];
            if (failureByte > 0 && !Enum.IsDefined((ContentReadFailureKind)failureByte)) throw Invalid();
            if (createdTicks < 0 || createdTicks > DateTimeOffset.MaxValue.UtcTicks + 1 ||
                accessedTicks < 0 || accessedTicks > DateTimeOffset.MaxValue.UtcTicks + 1) throw Invalid();
            DateTimeOffset? created = createdTicks == 0 ? null : new DateTimeOffset(createdTicks - 1, TimeSpan.Zero);
            DateTimeOffset? accessed = accessedTicks == 0 ? null : new DateTimeOffset(accessedTicks - 1, TimeSpan.Zero);
            var path = await ReadStringAsync(token).ConfigureAwait(false) ?? throw Invalid();
            var errorText = await ReadStringAsync(token).ConfigureAwait(false);
            if (failureByte != 0 && (errorText is null || (flags & 1) != 0)) throw Invalid();
            ArchiveMemberReference? member = null;
            if ((flags & 8) != 0)
            {
                await stream.ReadExactlyAsync(buffer.AsMemory(0, 4), token).ConfigureAwait(false);
                var (memberIndex, route) = DecodeArchiveIndex(BinaryPrimitives.ReadInt32LittleEndian(buffer));
                var hash = await ReadStringAsync(token, 64).ConfigureAwait(false) ?? throw Invalid();
                var name = await ReadStringAsync(token, 32767).ConfigureAwait(false) ?? throw Invalid();
                try { member = ArchiveMemberContract.Copy(new ArchiveMemberReference { ContainerPath = path,
                    ContainerSha256 = hash, EntryIndex = memberIndex, EntryName = name, UncompressedSize = size, Route = route }); }
                catch (Exception error) when (error is ArgumentException or NotSupportedException)
                { throw new InvalidDataException("候选清单中的压缩包成员无效。", error); }
            }
            MailAttachmentReference? mail = null;
            if ((flags & 64) != 0)
            {
                await stream.ReadExactlyAsync(buffer.AsMemory(0, 4), token).ConfigureAwait(false);
                var part = BinaryPrimitives.ReadInt32LittleEndian(buffer);
                var hash = await ReadStringAsync(token, 64).ConfigureAwait(false) ?? throw Invalid();
                var name = await ReadStringAsync(token, 32767).ConfigureAwait(false) ?? throw Invalid();
                try { mail = MailAttachmentContract.Copy(new MailAttachmentReference { MessagePath = path,
                    MessageSha256 = hash, PartIndex = part, Name = name, DecodedSize = size }); }
                catch (ArgumentException error) { throw new InvalidDataException("候选清单中的邮件附件无效。", error); }
            }
            ScopedArchiveMember[]? batch = null;
            if ((flags & 16) != 0)
            {
                await stream.ReadExactlyAsync(buffer.AsMemory(0, 4), token).ConfigureAwait(false);
                var count = BinaryPrimitives.ReadInt32LittleEndian(buffer);
                if (count is < 2 or > ScopedArchiveBatch.MaximumMembers) throw Invalid();
                batch = new ScopedArchiveMember[count];
                for (var memberNumber = 0; memberNumber < count; memberNumber++)
                {
                    await stream.ReadExactlyAsync(buffer.AsMemory(0, 38), token).ConfigureAwait(false);
                    var (memberIndex, route) = DecodeArchiveIndex(BinaryPrimitives.ReadInt32LittleEndian(buffer));
                    var memberSize = BinaryPrimitives.ReadInt64LittleEndian(buffer.AsSpan(4));
                    var memberTicks = BinaryPrimitives.ReadInt64LittleEndian(buffer.AsSpan(12));
                    var memberOffset = BinaryPrimitives.ReadInt16LittleEndian(buffer.AsSpan(20));
                    var memberCreated = BinaryPrimitives.ReadInt64LittleEndian(buffer.AsSpan(22));
                    var memberAccessed = BinaryPrimitives.ReadInt64LittleEndian(buffer.AsSpan(30));
                    if (memberCreated < 0 || memberCreated > DateTimeOffset.MaxValue.UtcTicks + 1 ||
                        memberAccessed < 0 || memberAccessed > DateTimeOffset.MaxValue.UtcTicks + 1) throw Invalid();
                    var hash = await ReadStringAsync(token, 64).ConfigureAwait(false) ?? throw Invalid();
                    var name = await ReadStringAsync(token, 32767).ConfigureAwait(false) ?? throw Invalid();
                    try
                    {
                        var reference = ArchiveMemberContract.Copy(new ArchiveMemberReference { ContainerPath = path,
                            ContainerSha256 = hash, EntryIndex = memberIndex, EntryName = name, UncompressedSize = memberSize, Route = route });
                        batch[memberNumber] = new(reference, new DateTimeOffset(memberTicks, TimeSpan.FromMinutes(memberOffset)))
                        {
                            CreatedUtc = memberCreated == 0 ? null : new DateTimeOffset(memberCreated - 1, TimeSpan.Zero),
                            AccessedUtc = memberAccessed == 0 ? null : new DateTimeOffset(memberAccessed - 1, TimeSpan.Zero)
                        };
                    }
                    catch (Exception error) when (error is ArgumentException or NotSupportedException)
                    { throw new InvalidDataException("候选清单中的压缩包成员批次无效。", error); }
                }
            }
            MailAttachmentReference[]? mailBatch = null;
            if ((flags & 128) != 0)
            {
                await stream.ReadExactlyAsync(buffer.AsMemory(0, 4), token).ConfigureAwait(false);
                var count = BinaryPrimitives.ReadInt32LittleEndian(buffer);
                if (count is < 2 or > ScopedMailBatch.MaximumMembers) throw Invalid();
                mailBatch = new MailAttachmentReference[count];
                for (var indexInBatch = 0; indexInBatch < count; indexInBatch++)
                {
                    await stream.ReadExactlyAsync(buffer.AsMemory(0, 12), token).ConfigureAwait(false);
                    var part = BinaryPrimitives.ReadInt32LittleEndian(buffer);
                    var memberSize = BinaryPrimitives.ReadInt64LittleEndian(buffer.AsSpan(4));
                    var hash = await ReadStringAsync(token, 64).ConfigureAwait(false) ?? throw Invalid();
                    var name = await ReadStringAsync(token, 32767).ConfigureAwait(false) ?? throw Invalid();
                    try { mailBatch[indexInBatch] = MailAttachmentContract.Copy(new MailAttachmentReference
                        { MessagePath = path, MessageSha256 = hash, PartIndex = part, Name = name, DecodedSize = memberSize }); }
                    catch (ArgumentException error) { throw new InvalidDataException("候选清单中的邮件附件批次无效。", error); }
                }
            }
            var resource = new DiscoveredResource(path, size, modified, errorText, (flags & 1) != 0, (flags & 2) != 0, (flags & 4) != 0, member, batch, (flags & 32) != 0)
            { MailAttachment = mail, MailBatch = mailBatch, CreatedUtc = created, AccessedUtc = accessed,
                FailureKind = failureByte == 0 ? null : (ContentReadFailureKind)failureByte };
            if (mailBatch is not null)
                try { _ = ScopedMailBatch.Copy(resource); }
                catch (ArgumentException error) { throw new InvalidDataException("候选清单中的邮件附件批次无效。", error); }
            if (batch is not null)
                try { _ = ScopedArchiveBatch.Copy(resource); }
                catch (ArgumentException error) { throw new InvalidDataException("候选清单中的压缩包成员批次无效。", error); }
            token.ThrowIfCancellationRequested();
            yield return resource;
        }
        token.ThrowIfCancellationRequested();
        if (stream.Position != sealedLength || stream.Length != sealedLength) throw Invalid();
    }

    private async ValueTask WriteStringAsync(string? value, CancellationToken token)
    {
        BinaryPrimitives.WriteInt32LittleEndian(buffer, value?.Length ?? -1);
        await stream.WriteAsync(buffer.AsMemory(0, 4), token).ConfigureAwait(false);
        if (value is null) return;
        for (var start = 0; start < value.Length;)
        {
            token.ThrowIfCancellationRequested();
            var count = Math.Min(buffer.Length / 2, value.Length - start);
            // Raw UTF-16 retains even an unusual path/error code unit without normalizing the candidate.
            for (var index = 0; index < count; index++)
                BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(index * 2), value[start + index]);
            await stream.WriteAsync(buffer.AsMemory(0, count * 2), token).ConfigureAwait(false);
            start += count;
        }
    }

    private async ValueTask<string?> ReadStringAsync(CancellationToken token, int maximumLength = int.MaxValue)
    {
        await stream.ReadExactlyAsync(buffer.AsMemory(0, 4), token).ConfigureAwait(false);
        var length = BinaryPrimitives.ReadInt32LittleEndian(buffer);
        if (length == -1) return null;
        if (length < 0 || length > maximumLength || (long)length * 2 > sealedLength - stream.Position) throw Invalid();
        var characters = new char[length];
        for (var start = 0; start < length;)
        {
            token.ThrowIfCancellationRequested();
            var count = Math.Min(buffer.Length / 2, length - start);
            await stream.ReadExactlyAsync(buffer.AsMemory(0, count * 2), token).ConfigureAwait(false);
            for (var index = 0; index < count; index++)
                characters[start + index] = (char)BinaryPrimitives.ReadUInt16LittleEndian(buffer.AsSpan(index * 2));
            start += count;
        }
        return new(characters);
    }

    public async ValueTask DisposeAsync()
    {
        if (disposed) return;
        disposed = true;
        await stream.DisposeAsync().ConfigureAwait(false);
    }

    // Candidate files are private to one running process; the sign bit reserves the new route.
    internal static int EncodeArchiveIndex(int index, ArchiveMemberRoute? route)
    {
        if (index < 0 || route is { } selected && selected != ArchiveMemberRoute.ExpandedCompoundTar)
            throw new ArgumentException("压缩包成员身份无效。");
        return route is null ? index : index | int.MinValue;
    }

    internal static (int Index, ArchiveMemberRoute? Route) DecodeArchiveIndex(int value) => value >= 0
        ? (value, null) : (value & int.MaxValue, ArchiveMemberRoute.ExpandedCompoundTar);

    private static InvalidDataException Invalid() => new("候选清单不完整，已停止本次检查。");

    internal static string LocalDirectory(string path)
    {
        var spelling = path.Replace('/', '\\');
        if (!Path.IsPathFullyQualified(path) || spelling.StartsWith(@"\\", StringComparison.Ordinal) ||
            spelling.StartsWith(@"\??\", StringComparison.Ordinal) || spelling.StartsWith(@"\Device\", StringComparison.OrdinalIgnoreCase))
            throw new IOException("请选择本机临时目录。");
        var full = Path.GetFullPath(path);
        if (OperatingSystem.IsWindows()) ValidateDevice(full, QueryDevice, File.GetAttributes);
        var drive = new DriveInfo(Path.GetPathRoot(full) ?? throw new IOException("临时目录不在本机磁盘。"));
        if (drive.DriveType is not (DriveType.Fixed or DriveType.Removable or DriveType.Ram or DriveType.CDRom))
            throw new IOException("请选择本机磁盘上的临时目录。");
        InspectAncestors(full, File.GetAttributes);
        return full;
    }

    internal static void ValidateDevice(string full, Func<string, string?> lookup, Func<string, FileAttributes> inspect)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        CheckDevice(full);
        void CheckDevice(string path)
        {
            if (path.Length < 3 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] != '\\' ||
                !seen.Add(path[..2]) || seen.Count > 8) throw new CandidateSpoolPathException();
            var target = lookup(path[..2]) ?? throw new CandidateSpoolPathException();
            if (target.StartsWith(@"\??\", StringComparison.Ordinal) || target.StartsWith(@"\DosDevices\", StringComparison.Ordinal))
            {
                var alias = target[(target.StartsWith(@"\??\", StringComparison.Ordinal) ? 4 : 12)..];
                if (!Path.IsPathFullyQualified(alias) || alias.StartsWith(@"\\", StringComparison.Ordinal)) throw new CandidateSpoolPathException();
                alias = Path.GetFullPath(alias);
                CheckDevice(alias);
                InspectAncestors(alias, inspect);
                return;
            }
            if (!target.StartsWith(@"\Device\Harddisk", StringComparison.OrdinalIgnoreCase) &&
                !target.StartsWith(@"\Device\CdRom", StringComparison.OrdinalIgnoreCase) &&
                !target.StartsWith(@"\Device\Floppy", StringComparison.OrdinalIgnoreCase) &&
                !target.StartsWith(@"\Device\Ramdisk", StringComparison.OrdinalIgnoreCase)) throw new CandidateSpoolPathException();
        }
    }

    private static string? QueryDevice(string drive)
    {
        var buffer = new char[32768];
        var length = QueryDosDeviceW(drive, buffer, (uint)buffer.Length);
        if (length == 0) return null;
        var end = Array.IndexOf(buffer, '\0', 0, (int)length);
        return new string(buffer, 0, end < 0 ? (int)length : end);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint QueryDosDeviceW(string name, [Out] char[] target, uint capacity);

    [StructLayout(LayoutKind.Sequential)]
    private struct FileIdentity
    {
        internal ulong Volume, Low, High;
        internal readonly bool Valid => (Low != 0 || High != 0) && (Low != ulong.MaxValue || High != ulong.MaxValue);
    }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int informationClass, out FileIdentity info, uint size);

    internal static void InspectAncestors(string full, Func<string, FileAttributes> inspect)
    {
        var root = Path.GetPathRoot(full) ?? throw new IOException("临时目录不在本机磁盘。");
        var current = root;
        foreach (var part in new[] { "" }.Concat(full[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries)))
        {
            if (part.Length != 0) current = Path.Combine(current, part);
            FileAttributes attributes;
            try { attributes = inspect(current); }
            catch (FileNotFoundException) { break; }
            catch (DirectoryNotFoundException) { break; }
            if ((attributes & FileAttributes.ReparsePoint) != 0)
                throw new CandidateSpoolPathException();
        }
    }
}

internal sealed class CandidateSpoolPathException() : IOException("临时目录不是可确认的本机普通位置。");
internal sealed class CandidateSpoolIdentityException() : IOException("临时文件身份无法确认。");
