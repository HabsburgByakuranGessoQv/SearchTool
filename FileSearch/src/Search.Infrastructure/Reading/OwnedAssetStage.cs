using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;
using ReaderAssetCachePrototype;
using ReaderAssetStageDraft;

namespace Search.Infrastructure.Reading;

internal sealed partial class OwnedStaging
{
    // One in-process staging tree. Unknown or replaced objects are never deleted.
    internal sealed class OwnedAssetStage(OwnedStaging session)
    {
        private const uint DirectoryAccess = 0x00120087, DirectoryOptions = 0x00200021;
        private const uint FileOptions = 0x00200040, Synchronize = 0x00100000;
        private readonly Dictionary<string, Item> items = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<Item> order = [];
        private readonly List<SafeFileHandle> retainedHandles = [];
        private string? name, path;
        private SafeFileHandle? root, mutationHandle, pendingHandle;
        private FileStream? activeWriter;
        private Identity rootId;
        private bool uncertain, created, finished, cleanupStarted, published;

        private sealed class Item(string relative, bool directory)
        {
            internal readonly string Relative = relative;
            internal readonly bool Directory = directory;
            internal Identity Id;
            internal bool Known;
        }

        internal string Path => path ?? throw new InvalidOperationException("Stage is not created.");
        internal bool Unresolved => uncertain || created && !finished;
        internal bool CanCleanup => !uncertain && created && !finished && !cleanupStarted && !published &&
            root is not null && pendingHandle is null && mutationHandle is null && activeWriter is null && order.All(item => item.Known);

        internal void Create(Action<string> reserving, Action createdCallback)
        {
            if (session.CacheOnly) throw new ReaderWorkspace.ReaderSessionCapacityException([]);
            if (name is not null) throw new InvalidOperationException("Stage creation already attempted.");
            var sessionPath = session.SessionDirectory;
            name = "stage-" + Guid.NewGuid().ToString("N");
            path = System.IO.Path.Combine(sessionPath, name);
            reserving(path);
            try
            {
                using var identity = WindowsIdentity.GetCurrent();
                var user = identity.User ?? throw new IOException("Current user unavailable.");
                var descriptor = AssetStage.NewStageSecurity(user).GetSecurityDescriptorBinaryForm();
                // Record the handle before any identity/security validation can fail.
                root = CreateRelative(session.directoryPin!, name, descriptor, DirectoryAccess, DirectoryOptions, 2);
                created = true;
                rootId = ReadIdentity(root, true);
                AssetStage.VerifyStage(new DirectoryInfo(path), user);
                _ = session.SessionDirectory;
                createdCallback();
            }
            catch { uncertain = true; throw; }
        }

        internal async Task WriteAsync(string relative, Func<FileStream, Task> action)
        {
            if (uncertain || !created || finished || cleanupStarted || root is null) throw new IOException("Stage is unavailable.");
            relative = ReaderAssetCache.ValidateRelative(relative);
            var parts = relative.Split('/');
            var parents = OpenParent(parts, createMissing: true);
            Exception? bodyFailure = null;
            try
            {
                var item = Reserve(relative, directory: false);
                SafeFileHandle? handle = null;
                FileStream stream;
                try
                {
                    handle = CreateRelative(parents.Handle, parts[^1], null, 0x40100080, FileOptions, 2, share: 0);
                    pendingHandle = handle;
                    item.Id = ReadIdentity(handle, false); item.Known = true;
                    stream = new FileStream(handle, FileAccess.Write, 65536, isAsync: true);
                    activeWriter = stream;
                    handle = null; pendingHandle = null;
                }
                catch (Exception original)
                {
                    uncertain = true;
                    if (handle is not null)
                    {
                        try { handle.Dispose(); pendingHandle = null; }
                        catch (Exception cleanup) { throw new AggregateException(original, cleanup); }
                    }
                    throw;
                }
                Exception? operation = null;
                try { await action(stream).ConfigureAwait(false); }
                catch (Exception error) { operation = error; throw; }
                finally
                {
                    try { await stream.DisposeAsync().ConfigureAwait(false); activeWriter = null; }
                    catch (Exception cleanup)
                    {
                        uncertain = true;
                        if (operation is not null) throw new AggregateException(operation, cleanup);
                        throw;
                    }
                }
            }
            catch (Exception error) { bodyFailure = error; throw; }
            finally
            {
                try { parents.Dispose(); }
                catch (Exception cleanup)
                {
                    if (bodyFailure is not null) throw new AggregateException(bodyFailure, cleanup);
                    throw;
                }
            }
        }
        private Item Reserve(string relative, bool directory)
        {
            var item = new Item(relative, directory);
            if (!items.TryAdd(relative, item)) throw new IOException("Duplicate stage entry.");
            try { order.Add(item); }
            catch { items.Remove(relative); throw; }
            return item;
        }

        private ParentScope OpenParent(string[] parts, bool createMissing)
        {
            var held = new ParentScope(this, root ?? throw new IOException("Stage root is unavailable."));
            try
            {
                var relative = "";
                for (var i = 0; i < parts.Length - 1; i++)
                {
                    relative = relative.Length == 0 ? parts[i] : relative + "/" + parts[i];
                    if (!items.TryGetValue(relative, out var item))
                    {
                        if (!createMissing) throw new IOException("Stage parent was not recorded.");
                        item = Reserve(relative, directory: true);
                        try
                        {
                            var child = CreateRelative(held.Handle, parts[i], null, DirectoryAccess, DirectoryOptions, 2);
                            pendingHandle = child;
                            held.Add(child);
                            pendingHandle = null;
                            item.Id = ReadIdentity(child, true); item.Known = true;
                        }
                        catch { uncertain = true; throw; }
                    }
                    else
                    {
                        if (!item.Directory || !item.Known) throw new IOException("Stage parent is not confirmed.");
                        var child = CreateRelative(held.Handle, parts[i], null, DirectoryAccess, DirectoryOptions, 1);
                        pendingHandle = child;
                        held.Add(child);
                        pendingHandle = null;
                        if (ReadIdentity(child, true) != item.Id) throw new IOException("Stage parent identity changed.");
                    }
                }
                return held;
            }
            catch (Exception original)
            {
                uncertain = true;
                try { held.Dispose(); }
                catch (Exception cleanup) { throw new AggregateException(original, cleanup); }
                throw;
            }
        }

        private sealed class ParentScope(OwnedAssetStage owner, SafeFileHandle root) : IDisposable
        {
            private readonly List<SafeFileHandle> handles = [];
            internal SafeFileHandle Handle => handles.Count == 0 ? root : handles[^1];
            internal void Add(SafeFileHandle handle) => handles.Add(handle);
            public void Dispose()
            {
                List<Exception>? failures = null;
                for (var i = handles.Count - 1; i >= 0; i--)
                {
                    try { handles[i].Dispose(); }
                    catch (Exception error) { owner.uncertain = true; owner.retainedHandles.Add(handles[i]); (failures ??= []).Add(error); }
                }
                if (failures is not null) throw new AggregateException(failures);
            }
        }

        internal void Publish(SafeFileHandle targetParent, string publicationName)
        {
            if (uncertain || !created || finished || cleanupStarted || published || root is null || name is null)
                throw new IOException("Stage publication is not confirmed safe.");
            if (!ReaderAssetLayout.TryGetSourceDigest(publicationName, out _))
                throw new IOException("Invalid asset publication name.");
            var confirmedNotMoved = false;
            try
            {
                root.Dispose(); root = null;
                mutationHandle = CreateRelative(session.directoryPin!, name, null, ReadAttributes | Delete | Synchronize, DirectoryOptions, 1);
                if (ReadIdentity(mutationHandle, true) != rootId) throw new IOException("Stage root identity changed.");
                var bytes = Encoding.Unicode.GetBytes(publicationName);
                var rootOffset = IntPtr.Size == 8 ? 8 : 4;
                var lengthOffset = rootOffset + IntPtr.Size;
                var nameOffset = lengthOffset + 4;
                var buffer = Marshal.AllocHGlobal(nameOffset + bytes.Length);
                try
                {
                    for (var i = 0; i < nameOffset + bytes.Length; i++) Marshal.WriteByte(buffer, i, 0);
                    Marshal.WriteIntPtr(buffer, rootOffset, targetParent.DangerousGetHandle());
                    Marshal.WriteInt32(buffer, lengthOffset, bytes.Length);
                    Marshal.Copy(bytes, 0, buffer + nameOffset, bytes.Length);
                    var status = NtSetAssetInformationFile(mutationHandle, out _, buffer, (uint)(nameOffset + bytes.Length), 10);
                    if (status == unchecked((int)0xC0000035))
                    {
                        mutationHandle.Dispose(); mutationHandle = null;
                        root = CreateRelative(session.directoryPin!, name, null, DirectoryAccess, DirectoryOptions, 1);
                        if (ReadIdentity(root, true) != rootId) throw new IOException("Stage root identity changed after publication collision.");
                        confirmedNotMoved = true;
                        throw new IOException("Asset publication target already exists.");
                    }
                    if (status != 0) throw new IOException($"Cannot publish asset stage: 0x{unchecked((uint)status):X8}.");
                    published = true;
                }
                finally { Marshal.FreeHGlobal(buffer); }
                mutationHandle.Dispose(); mutationHandle = null;
                finished = true;
            }
            catch { if (!confirmedNotMoved) uncertain = true; throw; }
        }

        [DllImport("ntdll.dll", EntryPoint = "NtSetInformationFile")]
        private static extern int NtSetAssetInformationFile(SafeFileHandle handle, out IoStatusBlock ioStatus,
            IntPtr information, uint length, int informationClass);
        internal void Cleanup()
        {
            if (!CanCleanup || root is null || name is null || path is null)
                throw new IOException("Stage cleanup is not confirmed safe.");
            cleanupStarted = true;
            try
            {
                for (var i = order.Count - 1; i >= 0; i--)
                {
                    var item = order[i];
                    if (!item.Known) throw new IOException("Stage entry identity is unknown.");
                    var parts = item.Relative.Split('/');
                    var parents = OpenParent(parts, createMissing: false);
                    Exception? operation = null;
                    try
                    {
                        mutationHandle = CreateRelative(parents.Handle, parts[^1], null,
                            ReadAttributes | Delete | Synchronize, item.Directory ? DirectoryOptions : FileOptions, 1);
                        if (ReadIdentity(mutationHandle, item.Directory) != item.Id) throw new IOException("Stage entry identity changed.");
                        MarkDelete(mutationHandle);
                        mutationHandle.Dispose(); mutationHandle = null;
                    }
                    catch (Exception error) { operation = error; throw; }
                    finally
                    {
                        try { parents.Dispose(); }
                        catch (Exception cleanup)
                        {
                            if (operation is not null) throw new AggregateException(operation, cleanup);
                            throw;
                        }
                    }
                    RequireAbsent(System.IO.Path.Combine(path, item.Relative.Replace('/', System.IO.Path.DirectorySeparatorChar)));
                }
                root.Dispose(); root = null;
                mutationHandle = CreateRelative(session.directoryPin!, name, null, ReadAttributes | Delete | Synchronize, DirectoryOptions, 1);
                if (ReadIdentity(mutationHandle, true) != rootId) throw new IOException("Stage root identity changed.");
                MarkDelete(mutationHandle);
                mutationHandle.Dispose(); mutationHandle = null;
                RequireAbsent(path);
                finished = true;
            }
            catch { uncertain = true; throw; }
        }
    }
}
