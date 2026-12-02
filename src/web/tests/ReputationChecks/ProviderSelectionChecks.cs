using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using HeroesWatch.Web.Accounts;
using Microsoft.Data.Sqlite;
using static HeroesWatch.ReputationChecks.Program;

namespace HeroesWatch.ReputationChecks;

internal static class ProviderSelectionChecks
{
    internal static void Run(string root)
    {
        Directory.CreateDirectory(root);
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = root, EnvironmentName = "Production" });
        var config = builder.Configuration;
        config.Sources.Clear();
        config.AddInMemoryCollection();
        var directory = Path.Combine(root, "accounts");
        config["Accounts:DataDirectory"] = directory;
        if (OperatingSystem.IsWindows())
            ProtectWindowsFixture(root);
        AccountStore Store(bool cli = false) => AccountStore.FromConfiguration(directory, config, builder.Environment, cli);

        Refuse(() => Store().Initialize(), "Production with no member provider");
        config["Accounts:Provider"] = "SQLite";
        Refuse(() => Store().Initialize(), "Production with normal SQLite");
        config["Accounts:Provider"] = "PostgreSQL";
        Refuse(() => Store().Initialize(), "Production with no PostgreSQL credential");
        config["Accounts:Provider"] = "SQLiteEmergencyRollback";
        Refuse(() => Store().Initialize(), "Emergency rollback without a database");
        Expect(!Directory.Exists(directory), "Refused providers must not initialize a substitute SQLite store.");

        config["Accounts:Provider"] = null;
        var cli = Store(cli: true);
        cli.Initialize();
        var member = AddMember(cli, "rollback@example.test");
        var revoked = cli.CreateMemberSession(member.Id);
        var active = cli.CreateMemberSession(member.Id);
        cli.RevokeMemberSession(member.Id, revoked.Token);
        config["Accounts:Provider"] = "SQLiteEmergencyRollback";
        config["Accounts:PostgreSqlConnectionFile"] = Path.Combine(root, "unused-credential");
        Refuse(() => Store().Initialize(), "Conflicting rollback and PostgreSQL configuration");
        config["Accounts:PostgreSqlConnectionFile"] = null;
        config["Accounts:DataDirectory"] = null;
        Refuse(() => Store().Initialize(), "Emergency rollback without an explicit checkpoint directory");
        config["Accounts:DataDirectory"] = directory;
        SqliteConnection.ClearAllPools();
        if (!OperatingSystem.IsWindows())
        {
            var file = Path.Combine(directory, "accounts.sqlite3");
            var ownerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            File.SetUnixFileMode(file, ownerOnly | UnixFileMode.GroupRead);
            Refuse(() => Store(), "Emergency rollback with a group-readable checkpoint");
            File.SetUnixFileMode(file, ownerOnly);
            foreach (var suffix in new[] { "-wal", "-shm", "-journal" })
            {
                var sidecar = file + suffix;
                Expect(!File.Exists(sidecar), "A cleanly closed fixture has no journal sidecars.");
                File.WriteAllBytes(sidecar, []);
                File.SetUnixFileMode(sidecar, ownerOnly | UnixFileMode.OtherRead);
                Refuse(() => Store(), "Emergency rollback with an exposed sidecar");
                File.Delete(sidecar);
                File.CreateSymbolicLink(sidecar, "absent-checkpoint-fixture");
                Refuse(() => Store(), "Emergency rollback with a dangling sidecar link");
                File.Delete(sidecar);
            }
        }
        var restored = Store();
        restored.Initialize();
        Expect(restored.FindMember(member.Id)?.Email == member.Email, "Emergency rollback must open the existing member checkpoint.");
        Expect(restored.ValidateMemberSession(member.Id, revoked.Token, revoked.IssuedAt) is null &&
            restored.ValidateMemberSession(member.Id, active.Token) is not null,
            "Emergency rollback must preserve session revocation and existing active sessions.");

        directory = Path.Combine(root, "empty");
        Directory.CreateDirectory(directory);
        config["Accounts:DataDirectory"] = directory;
        File.WriteAllBytes(Path.Combine(directory, "accounts.sqlite3"), []);
        Refuse(() => Store().Initialize(), "Emergency rollback with an empty file");
        builder.Environment.EnvironmentName = "Development";
        config["Accounts:Provider"] = null;
        Store().Initialize();
    }

    [SupportedOSPlatform("windows")]
    private static void ProtectWindowsFixture(string directory)
    {
        var identity = WindowsIdentity.GetCurrent();
        using (identity)
        {
            var acl = new DirectorySecurity();
            acl.SetOwner(identity.User!);
            acl.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            acl.AddAccessRule(new FileSystemAccessRule(identity.User!, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None,
                AccessControlType.Allow));
            new DirectoryInfo(directory).SetAccessControl(acl);
        }
    }

    private static void Refuse(Action action, string condition)
    {
        try
        {
            action();
        }
        catch (InvalidOperationException)
        {
            return;
        }
        throw new InvalidOperationException(condition + " should fail before serving.");
    }
}
