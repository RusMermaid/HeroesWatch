using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace HeroesWatch.Web.Accounts;

internal static class PrivateFilePermissions
{
    private const UnixFileMode OtherAccounts = UnixFileMode.GroupRead | UnixFileMode.GroupWrite |
        UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;

    internal static bool IsPrivate(FileSystemInfo item) => OperatingSystem.IsWindows() ? HasPrivateAcl(item) :
        (File.GetUnixFileMode(item.FullName) & OtherAccounts) == 0;

    [SupportedOSPlatform("windows")]
    private static bool HasPrivateAcl(FileSystemInfo item)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var current = identity.User;
        if (current is null)
            return false;
        var acl = item is DirectoryInfo directory ? (FileSystemSecurity)directory.GetAccessControl() :
            ((FileInfo)item).GetAccessControl();
        var descriptor = new RawSecurityDescriptor(acl.GetSecurityDescriptorBinaryForm(), 0);
        bool Trusted(SecurityIdentifier? sid) => sid is not null && (sid.Equals(current) ||
            sid.IsWellKnown(WellKnownSidType.LocalSystemSid) || sid.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid));

        // The owner can change the ACL even without an explicit allow entry.
        if (descriptor.DiscretionaryAcl is null || !Trusted(descriptor.Owner))
            return false;
        return acl.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().All(rule =>
            rule.AccessControlType != AccessControlType.Allow || Trusted(rule.IdentityReference as SecurityIdentifier));
    }
}
