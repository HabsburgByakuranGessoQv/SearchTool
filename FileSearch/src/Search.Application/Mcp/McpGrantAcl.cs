using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace Search.Application;

// Conservative descriptor check only: callers must independently secure and verify parent paths.
[SupportedOSPlatform("windows")]
internal static class McpGrantAcl
{
    // This examines one parent descriptor, not the complete path or a stable directory handle.
    internal static bool HasRestrictedParentDacl(RawSecurityDescriptor descriptor, SecurityIdentifier user)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        ArgumentNullException.ThrowIfNull(user);
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        if (descriptor.Owner != user && descriptor.Owner != system && descriptor.Owner != administrators ||
            descriptor.DiscretionaryAcl is not { } acl ||
            (descriptor.ControlFlags & (ControlFlags.DiscretionaryAclPresent | ControlFlags.DiscretionaryAclProtected)) !=
            (ControlFlags.DiscretionaryAclPresent | ControlFlags.DiscretionaryAclProtected))
            return false;
        // Only read, traverse, read-control and synchronization rights are permitted for others.
        // Unknown or future access bits fail closed rather than being assumed harmless.
        const uint safeRights = 0x80000000 | 0x20000000 | 0x00100000 | 0x00020000 |
            0x00000001 | 0x00000008 | 0x00000020 | 0x00000080;
        foreach (GenericAce item in acl)
        {
            if (item is not CommonAce ace || ace.IsCallback ||
                ace.AceQualifier is not (AceQualifier.AccessAllowed or AceQualifier.AccessDenied))
                return false;
            if (ace.AceQualifier == AceQualifier.AccessAllowed && ace.SecurityIdentifier != user &&
                ace.SecurityIdentifier != system && ace.SecurityIdentifier != administrators &&
                ((uint)ace.AccessMask & ~safeRights) != 0)
                return false;
        }
        return true;
    }

    internal static bool HasRestrictedDacl(RawSecurityDescriptor descriptor, SecurityIdentifier user)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        ArgumentNullException.ThrowIfNull(user);
        if (descriptor.Owner != user || descriptor.DiscretionaryAcl is not { } acl ||
            (descriptor.ControlFlags & (ControlFlags.DiscretionaryAclPresent | ControlFlags.DiscretionaryAclProtected)) !=
            (ControlFlags.DiscretionaryAclPresent | ControlFlags.DiscretionaryAclProtected))
            return false;
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        foreach (GenericAce item in acl)
        {
            if (item is not CommonAce ace || ace.IsCallback ||
                ace.AceQualifier is not (AceQualifier.AccessAllowed or AceQualifier.AccessDenied))
                return false;
            if (ace.AceQualifier == AceQualifier.AccessAllowed && ace.SecurityIdentifier != user &&
                ace.SecurityIdentifier != system && ace.SecurityIdentifier != administrators)
                return false;
        }
        return true;
    }
}
