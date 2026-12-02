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
