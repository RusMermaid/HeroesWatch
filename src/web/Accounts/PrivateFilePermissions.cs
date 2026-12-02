using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace HeroesWatch.Web.Accounts;

internal static class PrivateFilePermissions
{
    private const UnixFileMode OtherAccounts = UnixFileMode.GroupRead | UnixFileMode.GroupWrite |
        UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;

    private const int TypeMask = 0xF000;
    private const int DirectoryType = 0x4000;
    private const int RegularFileType = 0x8000;
    private const int SymbolicLinkType = 0xA000;

    internal static bool IsPrivate(FileSystemInfo item) => OperatingSystem.IsWindows() ? HasPrivateAcl(item) :
        HasPrivateUnixPath(item);

    internal static bool IsPrivateSqliteCheckpoint(string directory)
    {
        var parent = new DirectoryInfo(directory);
        if (!parent.Exists || parent.Attributes.HasFlag(FileAttributes.ReparsePoint) || !IsPrivate(parent))
            return false;

        var path = Path.Combine(parent.FullName, "accounts.sqlite3");
        foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" })
        {
            var item = new FileInfo(path + suffix);
            if (item.LinkTarget is not null || Directory.Exists(item.FullName))
                return false;
            if (!item.Exists)
            {
                if (suffix.Length == 0)
                    return false;
                continue;
            }
            if (item.Attributes.HasFlag(FileAttributes.ReparsePoint) || !IsPrivate(item))
                return false;
        }
        return true;
    }

    internal static bool IsTrustedUnixOwner(uint owner, uint effectiveUser) => owner == 0 || owner == effectiveUser;

    private static bool HasPrivateUnixPath(FileSystemInfo item)
    {
        if (!(OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()) ||
            !uint.TryParse(RunUnixTool("/usr/bin/id", "-u"), NumberStyles.None, CultureInfo.InvariantCulture,
                out var effectiveUser))
            return false;

        try
        {
            return HasPrivateUnixPath(item.FullName, item is DirectoryInfo ? DirectoryType : RegularFileType, effectiveUser);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool HasPrivateUnixPath(string path, int expectedType, uint user)
    {
        var pending = new Stack<string>();
        PushPath(pending, path);
        var directory = "/";
        if (ReadUnixMode(directory, user) is not { } rootMode || !IsTrustedDirectory(rootMode))
            return false;

        var links = 0;
        string? privateBoundary = null;
        while (pending.TryPop(out var component))
        {
            if (component == ".")
                continue;
            if (component == "..")
            {
                if (directory == privateBoundary)
                    privateBoundary = null;
                directory = Path.GetDirectoryName(directory) ?? "/";
                continue;
            }

            var next = Path.Combine(directory, component);
            if (ReadUnixMode(next, user) is not { } mode)
                return false;
            if (pending.Count == 0)
                return (mode & TypeMask) == expectedType && (mode & (int)OtherAccounts) == 0;

            if ((mode & TypeMask) == SymbolicLinkType)
            {
                if (++links > 40 || new DirectoryInfo(next).LinkTarget is not { } target)
                    return false;
                if (target.StartsWith('/'))
                {
                    directory = "/";
                    privateBoundary = null;
                }
                PushPath(pending, target);
            }
            else
            {
                if ((mode & TypeMask) != DirectoryType ||
                    (privateBoundary is null && !IsTrustedDirectory(mode)))
                    return false;

                // Once a trusted ancestor blocks traversal, broader mode bits below it cannot
                // grant a different account access to a descendant through this path.
                const UnixFileMode traversal = UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
                if (privateBoundary is null && (mode & (int)traversal) == 0)
                    privateBoundary = next;
                directory = next;
            }
        }
        return false;
    }

    private static void PushPath(Stack<string> pending, string path)
    {
        var components = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (var i = components.Length - 1; i >= 0; i--)
            pending.Push(components[i]);
    }

    private static bool IsTrustedDirectory(int mode)
    {
        const UnixFileMode writable = UnixFileMode.GroupWrite | UnixFileMode.OtherWrite;
        // A trusted sticky directory such as /tmp protects the verified owner of each entry.
        return (mode & TypeMask) == DirectoryType &&
            ((mode & (int)writable) == 0 || (mode & (int)UnixFileMode.StickyBit) != 0);
    }

    private static int? ReadUnixMode(string path, uint user)
    {
        // Read the uid and raw type/mode without dereferencing the final component. Both platforms
        // ship stat; the native struct stat layout differs by OS and architecture.
        var mac = OperatingSystem.IsMacOS();
        var output = RunUnixTool("/usr/bin/stat", mac ? "-f" : "-c", mac ? "%u %p" : "%u %f", "--", path);
        var fields = output?.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (fields is not { Length: 2 } ||
            !uint.TryParse(fields[0], NumberStyles.None, CultureInfo.InvariantCulture, out var owner) ||
            !IsTrustedUnixOwner(owner, user) || (mac && !MacHasNoExtendedGrants(path)))
            return null;

        try
        {
            return Convert.ToInt32(fields[1], mac ? 8 : 16);
        }
        catch (Exception error) when (error is FormatException or OverflowException or ArgumentException)
        {
            return null;
        }
    }

    private static string? RunUnixTool(string file, params string[] arguments)
    {
        var start = new ProcessStartInfo(file)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        start.Environment.Clear();
        start.Environment["LC_ALL"] = "C";
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);

        try
        {
            using var process = Process.Start(start);
            if (process is null)
                return null;
            if (process.WaitForExit(3000))
                return process.ExitCode == 0 ? process.StandardOutput.ReadToEnd().Trim() : null;
            process.Kill();
        }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException)
        {
            // Privacy metadata could not be verified. Never log path names or command diagnostics here.
        }
        return null;
    }

    private static bool MacHasNoExtendedGrants(string path)
    {
        const int extendedAcl = 0x100;
        const int noEntry = 2;
        const int noAttribute = 93;
        const int endOfEntries = 22;
        const int deny = 2;
        const int nextEntry = -1;

        // Darwin ACLs can grant access without changing the Unix mode. Deny-only ACLs
        // may further restrict access, including macOS's ordinary home-directory ACL.
        var acl = MacGetAcl(path, extendedAcl);
        if (acl == IntPtr.Zero)
            return Marshal.GetLastPInvokeError() is noEntry or noAttribute;
        try
        {
            var index = 0;
            while (MacGetAclEntry(acl, index, out var entry) == 0)
            {
                if (MacGetAclTag(entry, out var tag) != 0 || tag != deny)
                    return false;
                index = nextEntry;
            }
            return Marshal.GetLastPInvokeError() == endOfEntries;
        }
        finally
        {
            MacFreeAcl(acl);
        }
    }

    private const string MacSystem = "/usr/lib/libSystem.B.dylib";

    [DllImport(MacSystem, EntryPoint = "acl_get_link_np", SetLastError = true)]
    private static extern IntPtr MacGetAcl([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int type);

    [DllImport(MacSystem, EntryPoint = "acl_get_entry", SetLastError = true)]
    private static extern int MacGetAclEntry(IntPtr acl, int index, out IntPtr entry);

    [DllImport(MacSystem, EntryPoint = "acl_get_tag_type")]
    private static extern int MacGetAclTag(IntPtr entry, out int tag);

    [DllImport(MacSystem, EntryPoint = "acl_free")]
    private static extern int MacFreeAcl(IntPtr acl);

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
