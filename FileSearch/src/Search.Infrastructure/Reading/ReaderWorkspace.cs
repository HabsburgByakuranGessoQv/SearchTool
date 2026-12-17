using System.Buffers.Binary;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;
using ReaderAssetCachePrototype;
using Search.Infrastructure.Files;

namespace Search.Infrastructure.Reading;

internal sealed partial class OwnedStaging
{
    // Bootstrap only. The Host must keep the writer lock and all workspace handles alive.
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    internal sealed class ReaderWorkspace : IDisposable
    {
        private static readonly string[] RootNames = ["reader-workspace", "reader-workspace-2"];
        private static readonly string[] CompactRootNames = ["rdr", "rdr-2"];
        private const string RecoveryName = "reader-workspace-recovery", CompactRecoveryName = "rdr-recovery";
        private const string SessionsName = "sessions", PublishedName = "published", IdentityName = "identity";

        private static bool IsCompact(string name) => name == CompactRecoveryName || CompactRootNames.Contains(name);
        private static string PublishedNameFor(string name) => IsCompact(name) ? "p" : PublishedName;

        private static (string[] Ordinary, string Recovery) WorkspaceNames(string data)
        {
            // Include the scoped publication suffix as well as the digest.
            // Prefer the existing shorter namespace before the launcher reaches
            // its path-sensitive region. Never rename or delete an old slot.
            var bin = Path.Combine(data, RootNames[0], PublishedName, new string('0', ReaderAssetLayout.MaximumPublicationNameLength), "jre", "bin");
            return JavaRuntimePath.PreferOrdinaryWorkspace(bin) ? (RootNames, RecoveryName) : (CompactRootNames, CompactRecoveryName);
        }
        private const uint DirectoryRead = 0x001200A1, DirectoryCreate = 0x001200A7, DirectoryOptions = 0x00200021;
        private const uint FileOptions = 0x00200040, GenericRead = 0x80000000, GenericWrite = 0x40000000;
        private const int RecordSize = 68;
        private readonly string dataPath, rootName;
        private readonly SafeFileHandle data, root, sessions, published;
        private readonly FileStream identityFile;
        private readonly Identity dataId, rootId, sessionsId, publishedId;

        private ReaderWorkspace(string dataPath, string rootName, SafeFileHandle data, SafeFileHandle root, SafeFileHandle sessions,
            SafeFileHandle published, FileStream identityFile, Identity dataId, Identity rootId, Identity sessionsId, Identity publishedId)
        {
            this.dataPath = dataPath; this.rootName = rootName; this.data = data; this.root = root; this.sessions = sessions;
            this.published = published; this.identityFile = identityFile; this.dataId = dataId;
            this.rootId = rootId; this.sessionsId = sessionsId; this.publishedId = publishedId;
        }

        internal sealed class WorkspaceAttempt
        {
            internal SafeFileHandle? Data, Root, Sessions, Published, Input, OutputHandle, CurrentData;
            internal FileStream? IdentityFile, Output;
            internal WindowsIdentity? Identity;
            internal bool OutputCloseStarted, CurrentCloseStarted, IdentityCloseStarted;

            internal void Release()
            {
                List<Exception> errors = [];
                if (OutputCloseStarted && Output is not null) errors.Add(new IOException("Workspace output close is unresolved."));
                else DisposeOne(ref Output, errors);
                if (CurrentCloseStarted && CurrentData is not null) errors.Add(new IOException("Workspace current data close is unresolved."));
                else DisposeOne(ref CurrentData, errors);
                if (IdentityCloseStarted && Identity is not null) errors.Add(new IOException("Workspace identity close is unresolved."));
                else DisposeOne(ref Identity, errors);
                DisposeOne(ref OutputHandle, errors); DisposeOne(ref Input, errors);
                DisposeOne(ref IdentityFile, errors); DisposeOne(ref Published, errors);
                DisposeOne(ref Sessions, errors); DisposeOne(ref Root, errors); DisposeOne(ref Data, errors);
                if (errors.Count != 0) throw new AggregateException("Workspace handles could not all be released.", errors);
            }

            private static void DisposeOne<T>(ref T? value, List<Exception> errors) where T : class, IDisposable
            {
                if (value is null) return;
                try { value.Dispose(); value = null; }
                catch (Exception error) { errors.Add(error); }
            }
        }
        // A full old session directory is checked before any new session is created.
        internal static (ReaderWorkspace Workspace, OwnedStaging Session) OpenAndCreateSession(
            string dataDirectory, string assetSource, ReaderAssetPurpose? purpose, DataAnchor expectedData,
            Action verifyWriterLock, ReaderResourceSession owner)
        {
            ArgumentNullException.ThrowIfNull(verifyWriterLock);
            ArgumentNullException.ThrowIfNull(owner);
            var path = LocalSourcePathPolicy.Validate(dataDirectory);
            var (ordinaryNames, recoveryName) = WorkspaceNames(path);
            var anchor = OpenHandle(path, false, true, 0x24);
            Exception? operationFailure = null;
            try
            {
            if (ReadIdentity(anchor, true) != expectedData.Identity || VolumeGuid(anchor) != expectedData.VolumeGuid)
                throw new IOException("Data directory changed before workspace selection.");
            ReaderWorkspace? existingRecovery = null;
            InvalidWorkspaceSlotException? invalidRecovery = null;
            owner.StartSelectionProbe();
            verifyWriterLock();
            try { existingRecovery = OpenSlot(path, recoveryName, expectedData, owner, createIfMissing: false); }
            catch (RecoveryWorkspaceAbsentException) { owner.ConfirmSelectionProbeClosed(); }
            catch (InvalidWorkspaceSlotException error) { owner.ConfirmSelectionProbeClosed(); invalidRecovery = error; }
            var recoveryWasAbsent = existingRecovery is null && invalidRecovery is null;
            var passes = existingRecovery is null ? new[] { ordinaryNames } : new[] { new[] { recoveryName }, ordinaryNames };
            var fullFailures = new List<Exception>();
            foreach (var rootNames in passes)
            {
                var failures = new List<Exception>();
                var presentNames = new List<string>();
                foreach (var rootName in rootNames)
                {
                    owner.StartSelectionProbe();
                    verifyWriterLock();
                    ReaderWorkspace workspace;
                    try { workspace = existingRecovery ?? OpenSlot(path, rootName, expectedData, owner, createIfMissing: recoveryWasAbsent); existingRecovery = null; }
                    catch (RecoveryWorkspaceAbsentException) when (!recoveryWasAbsent && rootName != recoveryName)
                    {
                        owner.ConfirmSelectionProbeClosed();
                        continue;
                    }
                    catch (InvalidWorkspaceSlotException error)
                    {
                        owner.ConfirmSelectionProbeClosed();
                        failures.Add(error); continue;
                    }
                    owner.TrackWorkspace(workspace);
                    presentNames.Add(rootName);
                    try
                    {
                        var session = CreateSession(workspace.SessionsPath, owner);
                        return (workspace, session);
                    }
                    catch (SessionDirectoryFullException error)
                    {
                        try { workspace.Dispose(); }
                        catch (Exception cleanup) { throw new AggregateException(error, cleanup); }
                        owner.ClearWorkspace(workspace);
                        owner.ConfirmSelectionProbeClosed();
                        failures.Add(error);
                    }
                    catch (SessionAdmissionRefusedException error)
                    {
                        try { workspace.Dispose(); }
                        catch (Exception cleanup) { throw new AggregateException(error, cleanup); }
                        owner.ClearWorkspace(workspace);
                        owner.ConfirmSelectionProbeClosed();
                        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error.InnerException!).Throw();
                        throw;
                    }
                }
                var allFull = failures.Count == presentNames.Count && failures.All(error => error is SessionDirectoryFullException);
                if (invalidRecovery is not null && presentNames.Count == 0 && failures.Count == 0)
                    throw new ReaderWorkspaceUnavailableException(invalidRecovery);
                // An invalid ordinary slot must not hide a verified cache in the other slot.
                var ordinaryFallback = ReferenceEquals(rootNames, ordinaryNames) &&
                    (!recoveryWasAbsent || failures.Any(error => error is InvalidWorkspaceSlotException));
                if (allFull || ordinaryFallback)
                {
                    fullFailures.AddRange(failures.Where(error => error is SessionDirectoryFullException));
                    if (presentNames.Count != 0)
                    {
                        owner.StartSelectionProbe();
                        var digest = ReaderAssetCache.CurrentManifestDigest(assetSource, owner.ConfirmSelectionProbeClosed);
                        foreach (var rootName in presentNames)
                        {
                            owner.StartSelectionProbe();
                            verifyWriterLock();
                            var workspace = OpenSlot(path, rootName, expectedData, owner, createIfMissing: recoveryWasAbsent);
                            owner.TrackWorkspace(workspace);
                            bool matches;
                            try { matches = workspace.HasPublished(digest, purpose); }
                            catch (Exception error)
                            {
                                try { workspace.Dispose(); owner.ClearWorkspace(workspace); }
                                catch (Exception cleanup) { throw new AggregateException(error, cleanup); }
                                throw;
                            }
                            if (!matches)
                            {
                                workspace.Dispose(); owner.ClearWorkspace(workspace);
                                owner.ConfirmSelectionProbeClosed();
                                continue;
                            }
                            try
                            {
                                var session = CreateSession(workspace.SessionsPath, owner, allowCacheOnly: true);
                                return (workspace, session);
                            }
                            catch (SessionDirectoryFullException)
                            {
                                workspace.Dispose(); owner.ClearWorkspace(workspace);
                                owner.ConfirmSelectionProbeClosed();
                            }
                            catch (SessionAdmissionRefusedException error)
                            {
                                try { workspace.Dispose(); }
                                catch (Exception cleanup) { throw new AggregateException(error, cleanup); }
                                owner.ClearWorkspace(workspace);
                                owner.ConfirmSelectionProbeClosed();
                                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error.InnerException!).Throw();
                                throw;
                            }
                        }
                    }
                    if (allFull) continue;
                }
                throw new ReaderWorkspaceUnavailableException(new AggregateException(invalidRecovery is null ? failures : failures.Prepend(invalidRecovery)));
            }
            throw new ReaderSessionCapacityException(fullFailures, mayCreateRecovery: recoveryWasAbsent);
            }
            catch (Exception error) { operationFailure = error; throw; }
            finally
            {
                try { anchor.Dispose(); owner.ConfirmSelectionAnchorClosed(); }
                catch (Exception cleanup)
                {
                    Search.Infrastructure.Runtime.ReaderFaultPolicy.ThrowReadCleanupFailure(operationFailure, cleanup, CancellationToken.None);
                    throw;
                }
            }
        }

        internal sealed class ReaderSessionCapacityException(IEnumerable<Exception> failures, bool mayCreateRecovery = false)
            : IOException("Reader workspace is unavailable.", new AggregateException(failures))
        {
            internal bool MayCreateRecovery { get; } = mayCreateRecovery;
        }

        internal sealed class ReaderWorkspaceUnavailableException(Exception inner)
            : IOException("Reader workspace is unavailable.", inner);

        internal sealed class ExistingCacheUnavailableException(Exception? inner = null)
            : IOException("Existing reader cache is unavailable.", inner);

        internal string RootName => rootName;
        internal static string[] OtherRootNames(string current)
        {
            var compact = IsCompact(current);
            var ordinary = compact ? CompactRootNames : RootNames;
            var recovery = compact ? CompactRecoveryName : RecoveryName;
            return new[] { recovery, ordinary[0], ordinary[1] }.Where(name => name != current).ToArray();
        }

        // Opens only one existing, identity-verified slot; it cannot stage a new asset version.
        internal static (ReaderWorkspace Workspace, OwnedStaging Session) OpenExistingCachedSession(
            string dataDirectory, string assetSource, string rootName, ReaderAssetPurpose purpose, DataAnchor expectedData,
            Action verifyWriterLock, ReaderResourceSession owner)
        {
            var path = LocalSourcePathPolicy.Validate(dataDirectory);
            var (ordinaryNames, recoveryName) = WorkspaceNames(path);
            if (rootName != recoveryName && !ordinaryNames.Contains(rootName, StringComparer.Ordinal))
                throw new ArgumentException("Invalid reader workspace name.", nameof(rootName));
            var anchor = OpenHandle(path, false, true, 0x24);
            Exception? failure = null;
            try
            {
                if (ReadIdentity(anchor, true) != expectedData.Identity || VolumeGuid(anchor) != expectedData.VolumeGuid)
                    throw new IOException("Data directory changed before workspace selection.");
                owner.StartSelectionProbe();
                verifyWriterLock();
                var digest = ReaderAssetCache.CurrentManifestDigest(assetSource, owner.ConfirmSelectionProbeClosed);
                owner.StartSelectionProbe();
                verifyWriterLock();
                ReaderWorkspace workspace;
                try { workspace = OpenSlot(path, rootName, expectedData, owner, createIfMissing: false); }
                catch (Exception error) when (error is RecoveryWorkspaceAbsentException or InvalidWorkspaceSlotException)
                { owner.ConfirmSelectionProbeClosed(); throw new ExistingCacheUnavailableException(error); }
                bool matches;
                try { matches = workspace.HasPublished(digest, purpose); }
                catch (Exception error)
                {
                    try { workspace.Dispose(); owner.ClearWorkspace(workspace); owner.ConfirmSelectionProbeClosed(); }
                    catch (Exception cleanup) { throw new AggregateException(error, cleanup); }
                    throw;
                }
                if (!matches)
                {
                    workspace.Dispose(); owner.ClearWorkspace(workspace); owner.ConfirmSelectionProbeClosed();
                    throw new ExistingCacheUnavailableException();
                }
                try { return (workspace, CreateSession(workspace.SessionsPath, owner, allowCacheOnly: true, forceCacheOnly: true)); }
                catch (Exception error) when (error is SessionDirectoryFullException or SessionAdmissionRefusedException)
                {
                    try { workspace.Dispose(); owner.ClearWorkspace(workspace); owner.ConfirmSelectionProbeClosed(); }
                    catch (Exception cleanup) { throw new AggregateException(error, cleanup); }
                    if (error is SessionDirectoryFullException) throw new ExistingCacheUnavailableException(error);
                    throw;
                }
            }
            catch (Exception error) { failure = error; throw; }
            finally
            {
                try { anchor.Dispose(); owner.ConfirmSelectionAnchorClosed(); }
                catch (Exception cleanup)
                {
                    Search.Infrastructure.Runtime.ReaderFaultPolicy.ThrowReadCleanupFailure(failure, cleanup, CancellationToken.None);
                    throw;
                }
            }
        }

        internal static void PrepareRecoveryWorkspace(string dataDirectory, DataAnchor expectedData, Action verifyWriterLock,
            ReaderResourceSession owner, bool createOnly = false)
        {
            var path = LocalSourcePathPolicy.Validate(dataDirectory);
            owner.StartSelectionProbe();
            verifyWriterLock();
            var anchor = OpenHandle(path, false, true, 0x24);
            Exception? operationFailure = null;
            try
            {
                if (ReadIdentity(anchor, true) != expectedData.Identity || VolumeGuid(anchor) != expectedData.VolumeGuid)
                    throw new IOException("Data directory changed before recovery preparation.");
                ReaderWorkspace workspace;
                try { workspace = OpenSlot(path, WorkspaceNames(path).Recovery, expectedData, owner, createOnly: createOnly); }
                catch (InvalidWorkspaceSlotException) { owner.ConfirmSelectionProbeClosed(); throw; }
                verifyWriterLock();
                _ = workspace.SessionsPath;
                _ = workspace.PublishedPath;
                workspace.Dispose();
                owner.ClearWorkspace(workspace);
                owner.ConfirmSelectionProbeClosed();
            }
            catch (Exception error) { operationFailure = error; throw; }
            finally
            {
                try { anchor.Dispose(); owner.ConfirmSelectionAnchorClosed(); }
                catch (Exception cleanup)
                {
                    Search.Infrastructure.Runtime.ReaderFaultPolicy.ThrowReadCleanupFailure(operationFailure, cleanup, CancellationToken.None);
                    throw;
                }
            }
        }

        // Each slot is either newly created or fully verified; incomplete existing slots are never modified.
        private static ReaderWorkspace OpenSlot(string dataDirectory, string rootName, DataAnchor expectedData, ReaderResourceSession owner,
            bool createIfMissing = true, bool createOnly = false)
        {
            var path = LocalSourcePathPolicy.Validate(dataDirectory);
            var publishedName = PublishedNameFor(rootName);
            var attempt = new WorkspaceAttempt();
            owner.TrackWorkspaceAttempt(attempt);
            SafeFileHandle? data = null, root = null, sessions = null, published = null;
            FileStream? identityFile = null;
            var created = false;
            try
            {
                data = attempt.Data = OpenHandle(path, false, true, 0x24);
                var dataId = ReadIdentity(data, true);
                if (dataId != expectedData.Identity || VolumeGuid(data) != expectedData.VolumeGuid)
                    throw new IOException("Data directory changed between workspace attempts.");
                var identity = attempt.Identity = WindowsIdentity.GetCurrent();
                var user = identity.User ?? throw new IOException("Current user unavailable.");
                var security = new DirectorySecurity();
                security.SetOwner(user); security.SetAccessRuleProtection(true, false);
                security.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.FullControl,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
                var descriptor = security.GetSecurityDescriptorBinaryForm();
                try
                {
                    if (!createIfMissing)
                    {
                        try { root = attempt.Root = CreateRelative(data, rootName, null, DirectoryRead, DirectoryOptions, 1); }
                        catch (RelativeOpenException error) when (error.Status is unchecked((int)0xC0000034) or unchecked((int)0xC000003A))
                        { throw new RecoveryWorkspaceAbsentException(); }
                    }
                    else
                    {
                        try
                        {
                            root = attempt.Root = CreateRelative(data, rootName, descriptor, DirectoryCreate, DirectoryOptions, 2);
                            created = true;
                        }
                        catch (RelativeOpenException error) when (error.Status == unchecked((int)0xC0000035))
                        {
                            if (createOnly) throw new InvalidWorkspaceSlotException("Recovery workspace appeared during preparation.", error);
                            root = attempt.Root = CreateRelative(data, rootName, null, DirectoryRead, DirectoryOptions, 1);
                            created = false;
                        }
                    }
                }
                catch (RelativeOpenException error) when (error.Status == unchecked((int)0xC0000103))
                { throw new InvalidWorkspaceSlotException("Reader workspace is not a directory.", error); }
                RequireName(root, rootName);
                var rootId = ReadSlotIdentity(root, true);
                VerifyPrivate(root, user);
                if (created)
                {
                    sessions = attempt.Sessions = CreateRelative(root, SessionsName, descriptor, DirectoryRead, DirectoryOptions, 2);
                    published = attempt.Published = CreateRelative(root, publishedName, descriptor, DirectoryRead, DirectoryOptions, 2);
                }
                else
                {
                    sessions = attempt.Sessions = OpenRequired(root, SessionsName, DirectoryRead, DirectoryOptions);
                    published = attempt.Published = OpenRequired(root, publishedName, DirectoryRead, DirectoryOptions);
                }
                RequireName(sessions, SessionsName); RequireName(published, publishedName);
                var sessionsId = ReadSlotIdentity(sessions, true); var publishedId = ReadSlotIdentity(published, true);
                VerifyPrivate(sessions, user); VerifyPrivate(published, user);
                var expected = MakeRecord(data, root, sessions, published, dataId, rootId, sessionsId, publishedId);
                if (created)
                {
                    attempt.OutputHandle = CreateRelative(root, IdentityName, null, GenericWrite | 0x00100080, FileOptions, 2, share: 0);
                    attempt.Output = new FileStream(attempt.OutputHandle, FileAccess.Write, 4096, isAsync: true);
                    attempt.OutputHandle = null;
                    attempt.Output.Write(expected); attempt.Output.Flush(flushToDisk: true);
                    attempt.OutputCloseStarted = true;
                    attempt.Output.Dispose(); attempt.Output = null; attempt.OutputCloseStarted = false;
                }
                var input = attempt.Input = created
                    ? CreateRelative(root, IdentityName, null, GenericRead | 0x00100080, FileOptions, 1, share: 1)
                    : OpenRequired(root, IdentityName, GenericRead | 0x00100080, FileOptions, share: 1);
                _ = ReadSlotIdentity(input, false); RequireName(input, IdentityName);
                identityFile = attempt.IdentityFile = new FileStream(input, FileAccess.Read, 4096, isAsync: true);
                attempt.Input = null;
                if (identityFile.Length != RecordSize) throw new InvalidWorkspaceSlotException("Reader workspace record is incomplete.");
                var actual = new byte[RecordSize]; identityFile.ReadExactly(actual);
                if (!actual.AsSpan().SequenceEqual(expected)) throw new InvalidWorkspaceSlotException("Reader workspace identity differs.");
                attempt.CurrentData = OpenHandle(path, false, true);
                if (ReadIdentity(attempt.CurrentData, true) != dataId) throw new IOException("Data directory changed.");
                attempt.CurrentCloseStarted = true;
                attempt.CurrentData.Dispose(); attempt.CurrentData = null; attempt.CurrentCloseStarted = false;
                attempt.IdentityCloseStarted = true;
                attempt.Identity.Dispose(); attempt.Identity = null; attempt.IdentityCloseStarted = false;
                var result = new ReaderWorkspace(path, rootName, data, root, sessions, published, identityFile, dataId, rootId, sessionsId, publishedId);
                owner.TrackWorkspace(result);
                attempt.Data = attempt.Root = attempt.Sessions = attempt.Published = null; attempt.IdentityFile = null;
                owner.ClearWorkspaceAttempt(attempt);
                return result;
            }
            catch (Exception error)
            {
                // A failed creation may have changed this slot; do not silently create another one.
                var original = created && error is InvalidWorkspaceSlotException
                    ? new IOException("New reader workspace could not be verified.", error) : error;
                try { attempt.Release(); owner.ClearWorkspaceAttempt(attempt); }
                catch (Exception cleanup) { throw new AggregateException(original, cleanup); }
                if (!ReferenceEquals(original, error)) throw original;
                throw;
            }
        }

        internal string SessionsPath { get { Verify(); return Path.Combine(dataPath, rootName, SessionsName); } }
        internal string PublishedPath { get { Verify(); return Path.Combine(dataPath, rootName, PublishedNameFor(rootName)); } }

        private bool HasPublished(string digest, ReaderAssetPurpose? purpose)
        {
            if (purpose is not { } requested)
                return HasPublication(digest) ||
                    HasPublication(ReaderAssetLayout.PublicationName(digest, ReaderAssetScope.Java)) ||
                    HasPublication(ReaderAssetLayout.PublicationName(digest, ReaderAssetScope.Managed)) ||
                    HasPublication(ReaderAssetLayout.PublicationName(digest, ReaderAssetScope.NativeText));
            var publication = ReaderAssetLayout.PublicationName(digest, requested);
            return HasPublication(publication) || (publication != digest && HasPublication(digest));
        }

        private bool HasPublication(string name)
        {
            Verify();
            try
            {
                using var target = CreateRelative(published, name, null, DirectoryRead, DirectoryOptions, 1);
                RequireName(target, name);
                _ = ReadIdentity(target, true);
                Verify();
                return true;
            }
            catch (RelativeOpenException error) when (error.Status is unchecked((int)0xC0000034) or unchecked((int)0xC000003A))
            { return false; }
        }

        private void Verify()
        {
            LocalSourcePathPolicy.Validate(dataPath);
            using var currentData = OpenHandle(dataPath, false, true);
            if (ReadIdentity(currentData, true) != dataId) throw new IOException("Data directory changed.");
            using var currentRoot = CreateRelative(data, rootName, null, DirectoryRead, DirectoryOptions, 1);
            using var currentSessions = CreateRelative(currentRoot, SessionsName, null, DirectoryRead, DirectoryOptions, 1);
            var publishedName = PublishedNameFor(rootName);
            using var currentPublished = CreateRelative(currentRoot, publishedName, null, DirectoryRead, DirectoryOptions, 1);
            RequireName(currentRoot, rootName); RequireName(currentSessions, SessionsName); RequireName(currentPublished, publishedName);
            if (ReadIdentity(currentRoot, true) != rootId || ReadIdentity(currentSessions, true) != sessionsId ||
                ReadIdentity(currentPublished, true) != publishedId) throw new IOException("Reader workspace changed.");
        }

        // The caller may dispose only after it has stopped using these paths; no files are removed here.
        public void Dispose() { identityFile.Dispose(); published.Dispose(); sessions.Dispose(); root.Dispose(); data.Dispose(); }

        private sealed class InvalidWorkspaceSlotException(string message, Exception? inner = null) : IOException(message, inner);
        private sealed class RecoveryWorkspaceAbsentException() : IOException("Recovery workspace does not exist.");

        // Only a missing required child in an already existing slot proves it incomplete.
        private static SafeFileHandle OpenRequired(SafeFileHandle parent, string name, uint access, uint options, uint share = ShareReadWrite)
        {
            try { return CreateRelative(parent, name, null, access, options, 1, share); }
            catch (RelativeOpenException error) when (error.Status is unchecked((int)0xC0000034) or unchecked((int)0xC000003A) or
                unchecked((int)0xC0000103) or unchecked((int)0xC00000BA))
            { throw new InvalidWorkspaceSlotException("Reader workspace object is missing or has the wrong type.", error); }
        }

        private static Identity ReadSlotIdentity(SafeFileHandle handle, bool directory)
        {
            try { return ReadIdentity(handle, directory); }
            catch (IOException error) { throw new InvalidWorkspaceSlotException("Reader workspace object identity is invalid.", error); }
        }

        private static void RequireName(SafeFileHandle handle, string expected)
        {
            if (!StringComparer.Ordinal.Equals(Path.GetFileName(FinalPath(handle)), expected))
                throw new InvalidWorkspaceSlotException("Reader workspace name differs.");
        }

        private static void VerifyPrivate(SafeFileHandle handle, SecurityIdentifier user)
        {
            var security = ReadDirectorySecurity(handle);
            var rules = security.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToArray();
            if (!user.Equals(security.GetOwner(typeof(SecurityIdentifier))) || !security.AreAccessRulesProtected ||
                rules.Length != 1 || rules[0].IsInherited || rules[0].AccessControlType != AccessControlType.Allow ||
                !user.Equals(rules[0].IdentityReference) || rules[0].FileSystemRights != FileSystemRights.FullControl ||
                rules[0].InheritanceFlags != (InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit) ||
                rules[0].PropagationFlags != PropagationFlags.None)
                throw new InvalidWorkspaceSlotException("Reader workspace access settings differ.");
        }

        private static byte[] MakeRecord(SafeFileHandle data, SafeFileHandle root, SafeFileHandle sessions, SafeFileHandle published,
            Identity dataId, Identity rootId, Identity sessionsId, Identity publishedId)
        {
            var volume = VolumeGuid(root);
            if (volume != VolumeGuid(data) || volume != VolumeGuid(sessions) || volume != VolumeGuid(published))
                throw new IOException("Reader workspace volumes differ.");
            var bytes = new byte[RecordSize];
            "FSW1"u8.CopyTo(bytes);
            if (!volume.TryWriteBytes(bytes.AsSpan(4, 16))) throw new IOException("Reader workspace volume unavailable.");
            WriteIdentity(bytes.AsSpan(20, 12), dataId);
            WriteIdentity(bytes.AsSpan(32, 12), rootId);
            WriteIdentity(bytes.AsSpan(44, 12), sessionsId);
            WriteIdentity(bytes.AsSpan(56, 12), publishedId);
            return bytes;
        }

        internal static Guid VolumeGuid(SafeFileHandle handle)
        {
            const string prefix = @"\\?\Volume{";
            var path = FinalPath(handle);
            if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) throw new IOException("Reader volume unavailable.");
            var end = path.IndexOf('}', prefix.Length);
            if (end < 0 || !Guid.TryParseExact(path.AsSpan(prefix.Length, end - prefix.Length), "D", out var volume))
                throw new IOException("Reader volume identity unavailable.");
            return volume;
        }

        private static void WriteIdentity(Span<byte> bytes, Identity identity)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(bytes, identity.Volume);
            BinaryPrimitives.WriteUInt32LittleEndian(bytes[4..], identity.High);
            BinaryPrimitives.WriteUInt32LittleEndian(bytes[8..], identity.Low);
        }
    }
}
