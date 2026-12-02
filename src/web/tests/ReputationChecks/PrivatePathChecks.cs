using System.Diagnostics;
using HeroesWatch.Web.Accounts;
using static HeroesWatch.ReputationChecks.Program;

namespace HeroesWatch.ReputationChecks;

internal static class PrivatePathChecks
{
    internal static void Run(string root)
    {
        // Creating Windows links requires OS-specific privileges. These are actual Unix filesystem fixtures.
        if (OperatingSystem.IsWindows())
            return;

        var assets = Directory.CreateDirectory(Path.Combine(root, "releases", "test", "wwwroot")).FullName;
        var state = Directory.CreateDirectory(Path.Combine(root, "private", "members")).FullName;
        var current = Directory.CreateSymbolicLink(Path.Combine(root, "current"), Path.Combine("releases", "test"));
        var exposedAlias = Directory.CreateSymbolicLink(Path.Combine(root, "alias"), Path.Combine("current", "wwwroot"));
        var privateAlias = Directory.CreateSymbolicLink(Path.Combine(root, "state"), Path.Combine("private", "members"));
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ContentRootPath = root, WebRootPath = Path.Combine(current.FullName, "wwwroot"), EnvironmentName = "Production"
        });

        CheckTrustedOwnership(root);

        const string fixture = "Host=/unused-private-socket;Database=heroeswatch_members;Username=heroeswatch_members_app";
        foreach (var folder in new[] { assets, state })
        {
            var file = Path.Combine(folder, "fixture.conf");
            File.WriteAllText(file, fixture);
            File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        var config = builder.Configuration;
        config["Accounts:Provider"] = "PostgreSQL";
        config["Accounts:DataDirectory"] = Path.Combine(state, "new-state");
        var direct = AccountPaths.DataDirectory(config, builder.Environment);
        config["Accounts:DataDirectory"] = Path.Combine(privateAlias.FullName, "new-state");
        var directory = AccountPaths.DataDirectory(config, builder.Environment);
        Expect(directory == direct && !Directory.Exists(directory),
            "A private parent alias resolves before the state directory is first created.");
        config["Accounts:PostgreSqlConnectionFile"] = Path.Combine(privateAlias.FullName, "fixture.conf");
        _ = AccountStore.FromConfiguration(directory, config, builder.Environment, operatorCommand: false);

        config["Accounts:PostgreSqlConnectionFile"] = Path.Combine(exposedAlias.FullName, "fixture.conf");
        Reject(() => AccountStore.FromConfiguration(directory, config, builder.Environment, operatorCommand: false));
        config["Accounts:DataDirectory"] = Path.Combine(exposedAlias.FullName, "future", "state");
        Reject(() => AccountPaths.DataDirectory(config, builder.Environment));

        config["Accounts:DataDirectory"] = privateAlias.FullName;
        var linkedHandoffs = Directory.CreateSymbolicLink(Path.Combine(state, "handoffs"), exposedAlias.FullName);
        Reject(() => AccountPaths.DataDirectory(config, builder.Environment));
        linkedHandoffs.Delete();
        File.CreateSymbolicLink(Path.Combine(assets, "public-link.conf"), Path.Combine(state, "fixture.conf"));
        config["Accounts:PostgreSqlConnectionFile"] = Path.Combine(exposedAlias.FullName, "public-link.conf");
        Reject(() => AccountStore.FromConfiguration(directory, config, builder.Environment, operatorCommand: false));
    }

    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    private static void CheckTrustedOwnership(string root)
    {
        Expect(PrivateFilePermissions.IsTrustedUnixOwner(0, 1234) &&
            PrivateFilePermissions.IsTrustedUnixOwner(1234, 1234) &&
            !PrivateFilePermissions.IsTrustedUnixOwner(5678, 1234) &&
            !PrivateFilePermissions.IsTrustedUnixOwner(1234, 0),
            "Private Unix paths must be owned by root or the effective service account.");

        const UnixFileMode ownerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        const UnixFileMode directoryOwnerOnly = ownerOnly | UnixFileMode.UserExecute;
        var parent = Directory.CreateDirectory(Path.Combine("/tmp", $"heroeswatch-owner-{Guid.NewGuid():N}"),
            directoryOwnerOnly);
        try
        {
            var privateDirectory = Directory.CreateDirectory(Path.Combine(parent.FullName, "protected"), directoryOwnerOnly);
            var credential = new FileInfo(Path.Combine(privateDirectory.FullName, "connection.conf"));
            File.WriteAllText(credential.FullName, "synthetic credentials");
            File.SetUnixFileMode(credential.FullName, ownerOnly);
            Expect(PrivateFilePermissions.IsPrivate(credential) && PrivateFilePermissions.IsPrivate(privateDirectory),
                "An effective-owner private directory and regular credential file are accepted.");

            var sharedWritable = directoryOwnerOnly | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;
            File.SetUnixFileMode(parent.FullName, sharedWritable);
            Expect(!PrivateFilePermissions.IsPrivate(credential) && !PrivateFilePermissions.IsPrivate(privateDirectory),
                "An exposed writable parent can undermine an otherwise private leaf.");

            File.SetUnixFileMode(parent.FullName, sharedWritable | UnixFileMode.StickyBit);
            Expect(PrivateFilePermissions.IsPrivate(credential),
                "An owner-checked sticky parent protects its child, as a standard temporary directory does.");

            // An ancestor without search permission shields this inner directory's mode bits.
            var shield = Directory.CreateDirectory(Path.Combine(root, "shield"), directoryOwnerOnly);
            var interior = Directory.CreateDirectory(Path.Combine(shield.FullName, "wider-modes"), directoryOwnerOnly);
            File.SetUnixFileMode(interior.FullName, sharedWritable);
            var interiorCredential = Path.Combine(interior.FullName, credential.Name);
            File.Copy(credential.FullName, interiorCredential);
            File.SetUnixFileMode(interiorCredential, ownerOnly);
            Expect(PrivateFilePermissions.IsPrivate(new FileInfo(interiorCredential)),
                "A trusted outer directory can shield a locally writable inner parent.");

            var alias = Directory.CreateSymbolicLink(Path.Combine(root, "protected-alias"), privateDirectory.FullName);
            Expect(PrivateFilePermissions.IsPrivate(new FileInfo(Path.Combine(alias.FullName, credential.Name))) &&
                !PrivateFilePermissions.IsPrivate(alias),
                "An owner-controlled ancestor alias may resolve to a trusted directory.");
            File.SetUnixFileMode(parent.FullName, sharedWritable);
            Expect(!PrivateFilePermissions.IsPrivate(new FileInfo(Path.Combine(alias.FullName, credential.Name))),
                "An alias from private storage cannot shield a shared writable target.");
            File.SetUnixFileMode(parent.FullName, directoryOwnerOnly);

            if (OperatingSystem.IsMacOS())
            {
                try
                {
                    EditMacAcl(credential, "+a", "everyone deny delete");
                    Expect(PrivateFilePermissions.IsPrivate(credential), "A macOS deny-only ACL is compatible with private mode.");
                    EditMacAcl(credential, "+a", "everyone allow read");
                    Expect(!PrivateFilePermissions.IsPrivate(credential), "macOS ACL grants can override a private mode.");
                }
                finally
                {
                    EditMacAcl(credential, "-N");
                }
            }

            File.SetUnixFileMode(credential.FullName, ownerOnly | UnixFileMode.OtherRead);
            Expect(!PrivateFilePermissions.IsPrivate(credential), "A credential with public permission is rejected.");
        }
        finally
        {
            File.SetUnixFileMode(parent.FullName, directoryOwnerOnly);
            parent.Delete(recursive: true);
        }
    }

    private static void EditMacAcl(FileInfo credential, params string[] arguments)
    {
        var command = new ProcessStartInfo("/bin/chmod") { UseShellExecute = false };
        foreach (var argument in arguments)
            command.ArgumentList.Add(argument);
        command.ArgumentList.Add(credential.FullName);
        using var chmod = Process.Start(command) ?? throw new InvalidOperationException("Could not start the ACL fixture.");
        chmod.WaitForExit();
        Expect(chmod.ExitCode == 0, "The synthetic macOS ACL should be set or cleared.");
    }

    private static void Reject(Action action)
    {
        try
        {
            action();
        }
        catch (InvalidOperationException reason) when (reason.Message.Contains("outside the public web root",
                   StringComparison.Ordinal))
        {
            return;
        }
        throw new InvalidOperationException("A member credential or state path traversed a public directory.");
    }
}
