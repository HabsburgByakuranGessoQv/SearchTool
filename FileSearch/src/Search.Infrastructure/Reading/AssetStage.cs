using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Search.Infrastructure.Files;

namespace ReaderAssetStageDraft;

// Isolated draft for non-sensitive program assets only; never pass documents or user data.
[System.Runtime.Versioning.SupportedOSPlatform("windows")]
internal sealed class AssetStage(string cacheRoot)
{
    private readonly string root = cacheRoot;
    internal string Root => root;
    private static readonly SecurityIdentifier AppPackages = new("S-1-15-2-1");
    private const InheritanceFlags ChildInheritance = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;

    internal void EnsureRoot()
    {
        var validated = LocalSourcePathPolicy.Validate(root);
        LocalSourcePathPolicy.Validate(Path.GetDirectoryName(validated) ?? throw new IOException("Missing root parent."));
        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User ?? throw new InvalidOperationException("Current user SID unavailable.");
        var security = new DirectorySecurity(); security.SetOwner(user); security.SetAccessRuleProtection(true, false);
        security.AddAccessRule(Rule(user, FileSystemRights.FullControl));
        var descriptor = security.GetSecurityDescriptorBinaryForm(); var memory = Marshal.AllocHGlobal(descriptor.Length);
        try
        {
            Marshal.Copy(descriptor, 0, memory, descriptor.Length);
            var attributes = new Native.SecurityAttributes { Length = Marshal.SizeOf<Native.SecurityAttributes>(), SecurityDescriptor = memory };
            if (!Native.CreateDirectory(@"\\?\" + validated, ref attributes))
            {
                var error = Marshal.GetLastWin32Error();
                if (error != 183) throw new Win32Exception(error, "Cannot create private Reader directory.");
            }
        }
        finally { Marshal.FreeHGlobal(memory); }
        VerifyRoot();
    }

    internal void VerifyRoot()
    {
        var validated = LocalSourcePathPolicy.Validate(root);
        if (!StringComparer.OrdinalIgnoreCase.Equals(validated, root) || !Directory.Exists(validated))
            throw new IOException("Private Reader root is unavailable.");
        var info = new DirectoryInfo(validated);
        if ((info.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("Linked Reader root.");
        using var identity = WindowsIdentity.GetCurrent();
        VerifyPrivateRoot(info, identity.User ?? throw new InvalidOperationException("Current user SID unavailable."));
    }

    internal string Create(Action<string> reserving, Action created)
    {
        var root = LocalSourcePathPolicy.Validate(this.root);
        if (!StringComparer.OrdinalIgnoreCase.Equals(root, this.root) || !Directory.Exists(root))
            throw new IOException("Owned test root is unavailable.");
        var rootInfo = new DirectoryInfo(root);
        if ((rootInfo.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("Linked test root.");
        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User ?? throw new InvalidOperationException("Current user SID unavailable.");
        VerifyPrivateRoot(rootInfo, user);
        var target = Path.Combine(root, "stage-" + Guid.NewGuid().ToString("N"));
        var descriptor = NewStageSecurity(user).GetSecurityDescriptorBinaryForm();
        var memory = Marshal.AllocHGlobal(descriptor.Length);
        try
        {
            Marshal.Copy(descriptor, 0, memory, descriptor.Length);
            var attributes = new Native.SecurityAttributes { Length = Marshal.SizeOf<Native.SecurityAttributes>(), SecurityDescriptor = memory };
            // Register the intended location before the native call. In particular,
            // do not lose track of a directory when later validation fails.
            reserving(target);
            if (!Native.CreateDirectory(target, ref attributes)) throw new Win32Exception(Marshal.GetLastWin32Error(), "Cannot create owned asset stage.");
            created();
        }
        finally { Marshal.FreeHGlobal(memory); }
        // On any post-creation failure, retain the new stage for independent inspection.
        var stage = new DirectoryInfo(target);
        if ((stage.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("Linked asset stage.");
        VerifyStage(stage, user);
        VerifyPrivateRoot(rootInfo, user);
        return target;
    }

    internal static DirectorySecurity NewStageSecurity(SecurityIdentifier user)
    {
        var security = new DirectorySecurity();
        security.SetOwner(user);
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(Rule(user, FileSystemRights.FullControl));
        security.AddAccessRule(Rule(AppPackages, FileSystemRights.ReadAndExecute));
        return security;
    }

    private static FileSystemAccessRule Rule(SecurityIdentifier sid, FileSystemRights rights) =>
        new(sid, rights, ChildInheritance, PropagationFlags.None, AccessControlType.Allow);

    private static void VerifyPrivateRoot(DirectoryInfo directory, SecurityIdentifier user)
    {
        var security = directory.GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access);
        var rules = security.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToArray();
        if (!user.Equals(security.GetOwner(typeof(SecurityIdentifier))) || !security.AreAccessRulesProtected || rules.Length != 1 ||
            !SameRule(rules[0], user, FileSystemRights.FullControl))
            throw new UnauthorizedAccessException("Test root must be a protected directory owned only by the current user.");
    }

    internal static void VerifyStage(DirectoryInfo directory, SecurityIdentifier user)
    {
        var security = directory.GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access);
        var rules = security.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToArray();
        if (!user.Equals(security.GetOwner(typeof(SecurityIdentifier))) || !security.AreAccessRulesProtected || rules.Length != 2 ||
            rules.Count(rule => SameRule(rule, user, FileSystemRights.FullControl)) != 1 ||
            rules.Count(rule => SameRule(rule, AppPackages, FileSystemRights.ReadAndExecute)) != 1)
            throw new UnauthorizedAccessException("Owned asset-stage access does not match the intended permissions.");
    }

    internal void VerifyTree(string root, IEnumerable<string> paths, CancellationToken cancellationToken)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User ?? throw new InvalidOperationException("Current user SID unavailable.");
        var stage = new DirectoryInfo(root);
        VerifyStage(stage, user);
        var directories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var relative in paths.Append("file-manifest.json"))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var file = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
            VerifyInherited(new FileInfo(file).GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access), user, false);
            var parent = Path.GetDirectoryName(file)!;
            while (!StringComparer.OrdinalIgnoreCase.Equals(parent, root))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (directories.Add(parent))
                    VerifyInherited(new DirectoryInfo(parent).GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access), user, true);
                parent = Path.GetDirectoryName(parent) ?? throw new IOException("Invalid stage path.");
            }
        }
    }

    private static void VerifyInherited(FileSystemSecurity security, SecurityIdentifier user, bool directory)
    {
        var rules = security.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToArray();
        var inheritance = directory ? ChildInheritance : InheritanceFlags.None;
        if (!user.Equals(security.GetOwner(typeof(SecurityIdentifier))) || security.AreAccessRulesProtected || rules.Length != 2 ||
            rules.Count(rule => SameInheritedRule(rule, user, FileSystemRights.FullControl, inheritance)) != 1 ||
            rules.Count(rule => SameInheritedRule(rule, AppPackages, FileSystemRights.ReadAndExecute, inheritance)) != 1)
            throw new UnauthorizedAccessException("Asset access does not match inherited read-only permissions.");
    }

    private static bool SameInheritedRule(FileSystemAccessRule rule, SecurityIdentifier sid, FileSystemRights rights, InheritanceFlags inheritance) =>
        rule.IdentityReference.Equals(sid) && rule.FileSystemRights == (rights | FileSystemRights.Synchronize) &&
        rule.AccessControlType == AccessControlType.Allow && rule.IsInherited && rule.InheritanceFlags == inheritance &&
        rule.PropagationFlags == PropagationFlags.None;

    private static bool SameRule(FileSystemAccessRule rule, SecurityIdentifier sid, FileSystemRights rights) =>
        rule.IdentityReference.Equals(sid) && rule.FileSystemRights == (rights | FileSystemRights.Synchronize) && rule.AccessControlType == AccessControlType.Allow &&
        !rule.IsInherited && rule.InheritanceFlags == ChildInheritance && rule.PropagationFlags == PropagationFlags.None;

    private static class Native
    {
        [StructLayout(LayoutKind.Sequential)]
        internal struct SecurityAttributes { public int Length; public IntPtr SecurityDescriptor; [MarshalAs(UnmanagedType.Bool)] public bool InheritHandle; }
        [DllImport("kernel32.dll", EntryPoint = "CreateDirectoryW", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool CreateDirectory(string path, ref SecurityAttributes attributes);
    }
}
