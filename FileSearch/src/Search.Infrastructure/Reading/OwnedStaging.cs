using System.ComponentModel;
using Search.Infrastructure.WindowsSandbox;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Search.Infrastructure.Files;

namespace Search.Infrastructure.Reading;

// A per-operation identity lease, never a lease on the user's original file.
[System.Runtime.Versioning.SupportedOSPlatform("windows")]
internal sealed partial class OwnedStaging : IDisposable
{
    private const uint ReadAttributes = 0x80, Delete = 0x10000, ShareReadWrite = 3;
    private const uint OpenExisting = 3, OpenReparsePoint = 0x00200000, BackupSemantics = 0x02000000;
    private const int SharingViolation = unchecked((int)0xC0000043);
    private readonly string directory, input;
    private readonly string originalDirectory;
    private readonly Identity directoryId;
    internal bool CacheOnly { get; }
    private Identity inputId;
    private readonly List<SafeFileHandle> ancestorPins;
    private readonly Reservation reservation;
    private SafeFileHandle? directoryPin;
    private FileStream? inputPin;
    private Task? earlyCleanup;
    private bool inputCreated, inputIdentityUnknown;
    private static readonly object reservationGate = new();
    private static readonly Reservation?[] reservations = new Reservation?[2];
    private static readonly Reservation?[] sessionReservations = new Reservation?[2];
    // This is distinct from in-process reservation exhaustion and lock contention.
    private sealed class SessionDirectoryFullException() : IOException("Reader session directory is full.");
    private sealed class SessionAdmissionRefusedException(ReaderCapacityException inner) : IOException("Reader session admission is unavailable.", inner);
    internal sealed class Reservation
    {
        internal required Reservation?[] Slots;
        internal readonly List<SafeFileHandle> Ancestors = [];
        internal SafeFileHandle? Child;
        internal OwnedStaging? Lease;
        internal bool CreationMayExist, Failed, Released;
    }

    private OwnedStaging(string directory, string input, string originalDirectory, Reservation reservation, SafeFileHandle directoryPin, Identity directoryId, bool cacheOnly)
    {
        this.directory = directory; this.input = input; this.originalDirectory = originalDirectory;
        this.reservation = reservation; this.ancestorPins = reservation.Ancestors; this.directoryPin = directoryPin;
        this.directoryId = directoryId; CacheOnly = cacheOnly;
    }

    internal static OwnedStaging Create(string directory, string input) => Create(directory, input, reservations, null);

    private static OwnedStaging Create(string directory, string input, Reservation?[] slots, Identity? expectedParent, ReaderResourceSession? owner = null, bool cacheOnly = false)
    {
        directory = LocalSourcePathPolicy.Validate(directory);
        input = LocalSourcePathPolicy.Validate(input);
        if (!Guid.TryParseExact(Path.GetFileName(directory), "N", out _) ||
            !StringComparer.OrdinalIgnoreCase.Equals(Path.GetDirectoryName(input), directory) ||
            !Path.GetFileName(input).StartsWith("input.", StringComparison.Ordinal))
            throw new IOException("Unexpected reader staging path.");
        Reservation reservation;
        lock (reservationGate)
        {
            // An uncertain reservation remains occupied; a separate GUID may use the other slot.
            var index = Array.IndexOf(slots, null);
            if (index < 0)
            {
                var error = new ReaderCapacityException();
                if (ReferenceEquals(slots, sessionReservations) && owner is not null) throw new SessionAdmissionRefusedException(error);
                throw error;
            }
            reservation = new Reservation { Slots = slots };
            owner?.TrackReservation(reservation);
            slots[index] = reservation;
        }
        var ancestors = reservation.Ancestors;
        SafeFileHandle? child = null;
        try
        {
            var parentPath = Path.GetDirectoryName(directory) ?? throw new IOException("Staging parent missing.");
            var root = Path.GetPathRoot(parentPath) ?? throw new IOException("Staging volume missing.");
            var parent = OpenHandle(root, false, true, 0x20);
            ancestors.Add(parent); _ = ReadIdentity(parent, true);
            var parts = parentPath[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0) throw new IOException("Staging parent cannot be a volume root.");
            for (var i = 0; i < parts.Length; i++)
            {
                parent = CreateRelative(parent, parts[i], null, 0x001000A0u | (i == parts.Length - 1 ? 4u : 0u), 0x00200021, 1);
                ancestors.Add(parent); _ = ReadIdentity(parent, true);
            }
            if (expectedParent is { } expected && ReadIdentity(parent, true) != expected)
                throw new IOException("Session parent changed during admission.");
            using var identity = WindowsIdentity.GetCurrent();
            var user = identity.User ?? throw new IOException("Current user unavailable.");
            var security = new DirectorySecurity();
            security.SetAccessRuleProtection(true, false);
            security.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            reservation.CreationMayExist = true;
            child = CreateRelative(parent, Path.GetFileName(directory), security.GetSecurityDescriptorBinaryForm(),
                0x00120082u | (ReferenceEquals(slots, sessionReservations) ? 4u : 0u), 0x00200021, 2);
            reservation.Child = child;
            var id = ReadIdentity(child, true);
            var actual = ReadDirectorySecurity(child);
            var actualOwner = actual.GetOwner(typeof(SecurityIdentifier));
            var rules = actual.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToArray();
            if ((!user.Equals(actualOwner) && identity.Owner?.Equals(actualOwner) != true) ||
                !actual.AreAccessRulesProtected || rules.Length != 1 || rules[0].IsInherited ||
                rules[0].AccessControlType != AccessControlType.Allow || !user.Equals(rules[0].IdentityReference) ||
                rules[0].FileSystemRights != FileSystemRights.FullControl ||
                rules[0].InheritanceFlags != (InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit) ||
                rules[0].PropagationFlags != PropagationFlags.None)
                throw new UnauthorizedAccessException("Staging directory access settings differ.");
            var stableDirectory = FinalPath(child);
            var lease = new OwnedStaging(stableDirectory, Path.Combine(stableDirectory, Path.GetFileName(input)), directory, reservation, child, id, cacheOnly);
            lock (reservationGate) { reservation.Lease = lease; owner?.TrackSession(lease); }
            return lease;
        }
        catch
        {
            if (reservation.CreationMayExist) { lock (reservationGate) reservation.Failed = true; }
            else
            {
                child?.Dispose(); foreach (var ancestor in ancestors.AsEnumerable().Reverse()) ancestor.Dispose();
                ReleaseReservation(reservation);
            }
            throw;
        }
    }

    // Empty old GUID directories are retained but do not consume the two nonempty slots.
    internal static OwnedStaging CreateSession(string parent, ReaderResourceSession? owner = null, bool allowCacheOnly = false, bool forceCacheOnly = false)
    {
        parent = LocalSourcePathPolicy.Validate(parent);
        using var parentPin = OpenHandle(parent, false, true, 0x00020023);
        var parentId = ReadIdentity(parentPin, true);
        using (var identity = WindowsIdentity.GetCurrent())
        {
            var user = identity.User ?? throw new IOException("Current user unavailable.");
            var security = ReadDirectorySecurity(parentPin);
            var securityOwner = security.GetOwner(typeof(SecurityIdentifier));
            var rules = security.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToArray();
            if ((!user.Equals(securityOwner) && identity.Owner?.Equals(securityOwner) != true) || !security.AreAccessRulesProtected ||
                rules.Length != 1 || rules[0].IsInherited || rules[0].AccessControlType != AccessControlType.Allow ||
                !user.Equals(rules[0].IdentityReference) || rules[0].FileSystemRights != FileSystemRights.FullControl ||
                rules[0].InheritanceFlags != (InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit) ||
                rules[0].PropagationFlags != PropagationFlags.None)
                throw new UnauthorizedAccessException("Session parent access settings differ.");
        }
        const string lockName = ".reader-session.lock";
        using var admission = OpenSessionAdmission(parentPin, lockName);
        _ = ReadIdentity(admission, false);
        if (!StringComparer.Ordinal.Equals(Path.GetFileName(FinalPath(admission)), lockName))
            throw new IOException("Session lock spelling is not exact.");
        var stableParent = FinalPath(parentPin);
        var inspected = 0; var occupied = 0;
        foreach (var entry in Directory.EnumerateFileSystemEntries(stableParent))
        {
            var name = Path.GetFileName(entry);
            if (StringComparer.Ordinal.Equals(name, lockName)) continue;
            // shortcut: cap retained empty entries to bound admission work; add verified recovery before raising it.
            if (++inspected > 256) throw new SessionDirectoryFullException();
            if (Guid.TryParseExact(name, "N", out _) && IsEmptySession(parentPin, name)) continue;
            if (++occupied == 2 && !allowCacheOnly) throw new SessionDirectoryFullException();
        }
        if (inspected == 256) throw new SessionDirectoryFullException();
        var path = Path.Combine(parent, Guid.NewGuid().ToString("N"));
        return Create(path, Path.Combine(path, "input.session"), sessionReservations, parentId, owner, cacheOnly: forceCacheOnly || allowCacheOnly && occupied >= 2);
    }

    private static SafeFileHandle OpenSessionAdmission(SafeFileHandle parent, string name)
    {
        try { return CreateRelative(parent, name, null, 0x00100081, 0x00200040, 3, share: 0, busyOnSharing: true); }
        catch (ReaderCapacityException error) { throw new SessionAdmissionRefusedException(error); }
    }

    private static bool IsEmptySession(SafeFileHandle parent, string name)
    {
        SafeFileHandle? child = null;
        try
        {
            child = CreateRelative(parent, name, null, 0x00100081, 0x00200021, 1);
            _ = ReadIdentity(child, true);
            return IsEmptyDirectoryHandle(child);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception)
        { return false; }
        finally { child?.Dispose(); }
    }

    private static bool IsEmptyDirectoryHandle(SafeFileHandle directory)
    {
        const int capacity = 4096, nameOffset = 64;
        var buffer = Marshal.AllocHGlobal(capacity);
        try
        {
            var restart = true; var dotSeen = false; var parentSeen = false;
            for (var attempt = 0; attempt < 3; attempt++)
            {
                var status = NtQueryDirectoryFile(directory, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, out var result,
                    buffer, capacity, 1, true, IntPtr.Zero, restart);
                restart = false;
                if (status == unchecked((int)0x80000006)) return true;
                if (status != 0) throw new IOException($"Cannot inspect session directory: 0x{unchecked((uint)status):X8}.");
                var used = result.Information.ToInt64();
                var length = Marshal.ReadInt32(buffer, 60);
                if (used < nameOffset || used > capacity || length < 0 || (length & 1) != 0 || length > used - nameOffset ||
                    Marshal.ReadInt32(buffer) != 0)
                    throw new IOException("Invalid session directory enumeration.");
                var name = Marshal.PtrToStringUni(buffer + nameOffset, length / 2);
                if (name == "." && !dotSeen) dotSeen = true;
                else if (name == ".." && !parentSeen) parentSeen = true;
                else return false;
            }
            throw new IOException("Session directory enumeration did not finish.");
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    internal static SafeFileHandle OpenExclusiveAssetLock(SafeFileHandle parent)
    {
        const string name = "reader-assets.lock";
        var handle = CreateRelative(parent, name, null, 0x00100081, 0x00200040, 3, share: 0, busyOnSharing: true);
        try
        {
            _ = ReadIdentity(handle, false);
            if (!StringComparer.Ordinal.Equals(Path.GetFileName(FinalPath(handle)), name))
                throw new IOException("Reader asset lock spelling differs.");
            return handle;
        }
        catch { handle.Dispose(); throw; }
    }

    // Original disk spelling is for APIs that reject volume GUID paths; the pin remains held.
    internal string SessionDirectory
    {
        get
        {
            var spelling = LocalSourcePathPolicy.Validate(originalDirectory);
            using var current = OpenHandle(spelling, false, true);
            if (ReadIdentity(current, true) != directoryId) throw new IOException("Session directory identity changed.");
            return spelling;
        }
    }

    internal FileStream CreateInput()
    {
        if (inputCreated) throw new InvalidOperationException("Staging input already created.");
        // Set before native entry: an interrupted create is not proof of absence.
        inputCreated = true; inputIdentityUnknown = true;
        SafeFileHandle? writer = null;
        try
        {
            writer = CreateRelative(directoryPin!, Path.GetFileName(input), null, 0x40100080, 0x00200040, 2);
            var identity = ReadIdentity(writer, false);
            var pin = CreateRelative(directoryPin!, Path.GetFileName(input), null, 0x80060000, 0x00200040, 1);
            try
            {
                if (ReadIdentity(pin, false) != identity) throw new IOException("Created input identity changed.");
                inputPin = new FileStream(pin, FileAccess.Read, 4096, isAsync: true);
            }
            catch { pin.Dispose(); throw; }
            inputId = identity; inputIdentityUnknown = false;
            var stream = new FileStream(writer, FileAccess.Write, 65536, isAsync: true);
            writer = null;
            return stream;
        }
        finally { writer?.Dispose(); }
    }

    // Call only after the copy stream has closed and before handing staging to the owner.
    internal async Task SealInputAsync(string expectedHash, CancellationToken cancellationToken)
    {
        var oldPin = inputPin ?? throw new InvalidOperationException("Input is not pinned.");
        SafeFileHandle? handle = CreateRelative(directoryPin!, Path.GetFileName(input), null, 0x80060000, 0x00200040, 1, share: 1);
        FileStream? sealedPin = null;
        try
        {
            if (ReadIdentity(handle, false) != inputId) throw new IOException("Staging input identity changed.");
            sealedPin = new FileStream(handle, FileAccess.Read, 4096, isAsync: true);
            handle = null; // FileStream now owns the handle.
            var actualHash = Convert.ToHexString(await SHA256.HashDataAsync(sealedPin, cancellationToken).ConfigureAwait(false));
            if (!StringComparer.OrdinalIgnoreCase.Equals(actualHash, expectedHash))
                throw new IOException("Staging input changed during copy.");
            inputPin = sealedPin;
            sealedPin = null;
            oldPin.Dispose();
        }
        finally
        {
            sealedPin?.Dispose();
            handle?.Dispose();
        }
    }

    internal FileStream InputHandle => inputPin ?? throw new InvalidOperationException("Input is not pinned.");
    internal string WorkerInputPath
    {
        get
        {
            var actual = FinalPath(InputHandle.SafeFileHandle);
            if (!StringComparer.OrdinalIgnoreCase.Equals(actual, input)) throw new IOException("Staging path does not match pinned input.");
            return actual;
        }
    }

    internal void DeleteAfterWorker() => DeleteAfterWorker(retryInputSharing: false);

    internal bool TryDeleteAfterWorker() => DeleteAfterWorker(retryInputSharing: true);

    private bool DeleteAfterWorker(bool retryInputSharing)
    {
        try { return DeleteAfterWorkerCore(retryInputSharing); }
        catch { lock (reservationGate) reservation.Failed = true; throw; }
    }

    internal async Task DeleteBeforeWorkerAsync()
    {
        // The reservation roots this task and lease if the caller times out.
        Task pending;
        lock (reservationGate) pending = earlyCleanup = Task.Run(DeleteAfterWorker);
        await pending.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
    }

    internal static Task[] PendingCleanupTasks()
    {
        lock (reservationGate)
            return reservations.Select(item => item?.Lease?.earlyCleanup)
                .Where(task => task is not null).Cast<Task>().ToArray();
    }

    private bool DeleteAfterWorkerCore(bool retryInputSharing)
    {
        // The no-delete-share pins prevent replacement while the worker runs.
        // Reopening is checked against the original file ID before deletion.
        if (inputIdentityUnknown) throw new IOException("Created staging input identity is unknown.");
        if (inputCreated)
        {
            inputPin?.Dispose(); inputPin = null;
            SafeFileHandle deleteHandle;
            try
            {
                deleteHandle = CreateRelative(directoryPin!, Path.GetFileName(input), null, ReadAttributes | Delete, 0x00200040, 1);
            }
            catch (RelativeOpenException error) when (retryInputSharing && error.Status == SharingViolation)
            {
                // No deletion started. The directory and original input identity still bind a retry.
                return false;
            }
            using (deleteHandle)
            {
                if (ReadIdentity(deleteHandle, false) != inputId) throw new IOException("Staging input identity changed.");
                MarkDelete(deleteHandle);
            }
            RequireAbsent(input);
        }
        if (Directory.EnumerateFileSystemEntries(directory).Any())
            throw new IOException("Unexpected staging contents were retained.");
        directoryPin!.Dispose(); directoryPin = null;
        using (var folder = CreateRelative(ancestorPins[^1], Path.GetFileName(directory), null, ReadAttributes | Delete | 0x00100000, 0x00200021, 1))
        {
            if (ReadIdentity(folder, true) != directoryId) throw new IOException("Staging directory identity changed.");
            MarkDelete(folder);
        }
        RequireAbsent(directory);
        foreach (var ancestor in ancestorPins.AsEnumerable().Reverse()) ancestor.Dispose();
        ancestorPins.Clear();
        ReleaseReservation(reservation);
        return true;
    }

    public void Dispose()
    {
        lock (reservationGate)
        {
            if (!reservation.Released) { reservation.Failed = true; return; }
        }
        inputPin?.Dispose(); directoryPin?.Dispose(); inputPin = null; directoryPin = null;
    }

    private static void ReleaseReservation(Reservation reservation)
    {
        lock (reservationGate)
        {
            reservation.Released = true;
            for (var i = 0; i < reservation.Slots.Length; i++)
                if (ReferenceEquals(reservation.Slots[i], reservation)) reservation.Slots[i] = null;
        }
    }

    private static DirectorySecurity ReadDirectorySecurity(SafeFileHandle directory)
    {
        var status = GetSecurityInfo(directory, 1, 5, out _, out _, out _, out _, out var descriptor);
        if (status != 0) throw new Win32Exception((int)status, "Read created directory security.");
        try
        {
            var length = GetSecurityDescriptorLength(descriptor);
            if (length == 0 || length > 1024 * 1024) throw new IOException("Invalid directory security descriptor.");
            var bytes = new byte[checked((int)length)]; Marshal.Copy(descriptor, bytes, 0, bytes.Length);
            var security = new DirectorySecurity(); security.SetSecurityDescriptorBinaryForm(bytes); return security;
        }
        finally { LocalFree(descriptor); }
    }

    private static string FinalPath(SafeFileHandle handle)
    {
        var result = new StringBuilder(32768);
        var length = GetFinalPathNameByHandle(handle, result, (uint)result.Capacity, 1);
        if (length == 0 || length >= result.Capacity || !result.ToString().StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase))
            throw new IOException("Cannot establish volume-based staging path.");
        return result.ToString();
    }

    private static SafeFileHandle OpenHandle(string path, bool delete, bool directory, uint additionalAccess = 0)
    {
        var full = LocalSourcePathPolicy.Validate(path);
        var handle = CreateFile(@"\\?\" + full, ReadAttributes | additionalAccess | (delete ? Delete : 0), ShareReadWrite,
            IntPtr.Zero, OpenExisting, OpenReparsePoint | (directory ? BackupSemantics : 0), IntPtr.Zero);
        if (!handle.IsInvalid) return handle;
        var error = Marshal.GetLastWin32Error(); handle.Dispose();
        throw new Win32Exception(error, "Cannot open staging identity.");
    }

    private static Identity ReadIdentity(SafeFileHandle handle, bool directory)
    {
        if (!GetFileInformationByHandle(handle, out var info)) throw new Win32Exception(Marshal.GetLastWin32Error());
        if ((info.Attributes & 0x400) != 0 || ((info.Attributes & 0x10) != 0) != directory ||
            (info.IndexHigh | info.IndexLow) == 0 || (!directory && info.Links != 1))
            throw new IOException("Unexpected staging object type or link count.");
        return new Identity(info.Volume, info.IndexHigh, info.IndexLow);
    }

    private static void MarkDelete(SafeFileHandle handle)
    {
        byte delete = 1; // FILE_DISPOSITION_INFO contains one BOOLEAN.
        if (!SetFileInformationByHandle(handle, 4, ref delete, 1))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Cannot mark staging object for deletion.");
    }

    private static void RequireAbsent(string path)
    {
        try { _ = File.GetAttributes(path); }
        catch (FileNotFoundException) { return; }
        catch (DirectoryNotFoundException) { return; }
        throw new IOException("Staging deletion could not be confirmed.");
    }

    internal readonly record struct Identity(uint Volume, uint High, uint Low);
    internal readonly record struct DataAnchor(Identity Identity, Guid VolumeGuid);
    [StructLayout(LayoutKind.Sequential)] private struct UnicodeString { public ushort Length, MaximumLength; public IntPtr Buffer; }
    [StructLayout(LayoutKind.Sequential)] private struct ObjectAttributes { public int Length; public IntPtr RootDirectory, ObjectName; public uint Attributes; public IntPtr SecurityDescriptor, SecurityQos; }
    [StructLayout(LayoutKind.Sequential)] private struct IoStatusBlock { public IntPtr Status, Information; }

    private static SafeFileHandle CreateRelative(SafeFileHandle parent, string name, byte[]? descriptor, uint access, uint options, uint disposition, uint share = ShareReadWrite, bool busyOnSharing = false)
    {
        var text = Marshal.StringToHGlobalUni(name);
        var unicode = IntPtr.Zero; var security = IntPtr.Zero;
        try
        {
            unicode = Marshal.AllocHGlobal(Marshal.SizeOf<UnicodeString>());
            Marshal.StructureToPtr(new UnicodeString { Length = checked((ushort)(name.Length * 2)),
                MaximumLength = checked((ushort)((name.Length + 1) * 2)), Buffer = text }, unicode, false);
            if (descriptor is not null) { security = Marshal.AllocHGlobal(descriptor.Length); Marshal.Copy(descriptor, 0, security, descriptor.Length); }
            var attributes = new ObjectAttributes { Length = Marshal.SizeOf<ObjectAttributes>(), RootDirectory = parent.DangerousGetHandle(),
                ObjectName = unicode, Attributes = 0x40, SecurityDescriptor = security };
            var status = NtCreateFile(out var raw, access, ref attributes, out var result, IntPtr.Zero, 0, share, disposition, options, IntPtr.Zero, 0);
            if (busyOnSharing && status == SharingViolation)
                throw new ReaderCapacityException();
            if (status != 0) throw new RelativeOpenException(status);
            var handle = new SafeFileHandle(raw, ownsHandle: true);
            if (disposition == 2 && result.Information != new IntPtr(2)) { handle.Dispose(); throw new IOException("Staging object was not newly created."); }
            return handle;
        }
        finally { if (security != IntPtr.Zero) Marshal.FreeHGlobal(security); if (unicode != IntPtr.Zero) Marshal.FreeHGlobal(unicode); Marshal.FreeHGlobal(text); }
    }
    private sealed class RelativeOpenException(int status) : IOException($"Cannot create or open staging object: 0x{unchecked((uint)status):X8}.")
    {
        internal int Status { get; } = status;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct FileInfoNative
    {
        public uint Attributes, CreationLow, CreationHigh, AccessLow, AccessHigh, WriteLow, WriteHigh;
        public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }
    [DllImport("ntdll.dll")]
    private static extern int NtCreateFile(out IntPtr handle, uint access, ref ObjectAttributes attributes, out IoStatusBlock status,
        IntPtr size, uint fileAttributes, uint share, uint disposition, uint options, IntPtr ea, uint eaSize);
    [DllImport("ntdll.dll")]
    private static extern int NtQueryDirectoryFile(SafeFileHandle handle, IntPtr eventHandle, IntPtr apcRoutine, IntPtr apcContext,
        out IoStatusBlock status, IntPtr information, uint length, int informationClass,
        [MarshalAs(UnmanagedType.U1)] bool returnSingleEntry, IntPtr fileName, [MarshalAs(UnmanagedType.U1)] bool restartScan);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern uint GetSecurityInfo(SafeFileHandle handle, int type, uint information, out IntPtr owner, out IntPtr group, out IntPtr dacl, out IntPtr sacl, out IntPtr descriptor);
    [DllImport("advapi32.dll")] private static extern uint GetSecurityDescriptorLength(IntPtr descriptor);
    [DllImport("kernel32.dll")] private static extern IntPtr LocalFree(IntPtr memory);
    [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle file, StringBuilder path, uint size, uint flags);
    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileInfoNative information);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle file, int kind, ref byte information, uint size);
}
