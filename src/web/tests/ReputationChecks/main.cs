using HeroesWatch.SecurityChecks;
using HeroesWatch.Web.Accounts;
using Microsoft.Data.Sqlite;

namespace HeroesWatch.ReputationChecks;

internal static class Program
{
    public static async Task Main(string[] args)
    {
        CheckSqliteVersion();
        if (args is ["--sqlite-version"])
            return;

        var root = Directory.CreateTempSubdirectory("heroeswatch-reputation-checks-");
        try
        {
            PrivatePathChecks.Run(Path.Combine(root.FullName, "private-paths"));
            ProviderSelectionChecks.Run(Path.Combine(root.FullName, "provider-selection"));
            await AuthPrivacyChecks.RunAsync(Path.Combine(root.FullName, "auth-privacy"));
            CommunityDraftChecks.Run();
            await ReaderChecks.RunAsync();
            await StoreChecks.RunAsync(Path.Combine(root.FullName, "store"));
            await AccountChecks.RunAsync(Path.Combine(root.FullName, "account"));
            await SessionSecurityChecks.RunAsync(Path.Combine(root.FullName, "sessions"));
            var requests = Path.Combine(root.FullName, "email-requester");
            var requestClock = new FixtureClock();
            var requestStore = new AccountStore(requests, requestClock, dailyEmailCodeLimit: EmailRequesterChecks.DailyFixtureLimit);
            requestStore.Initialize();
            using var requestDatabase = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(requests, "accounts.sqlite3"),
                ForeignKeys = true
            }.ToString());
            requestDatabase.Open();
            EmailRequesterChecks.RunStore(requestStore, requestDatabase, requestClock);
            EmailRequesterChecks.RunBrowser(requests);
        }
        finally
        {
            root.Delete(recursive: true);
        }
        Console.WriteLine("Verified public reputation parsing, private account forms, durable awards and refreshes.");
    }

    private static void CheckSqliteVersion()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT sqlite_version()";
        var loaded = command.ExecuteScalar() as string;
        Expect(Version.TryParse(loaded, out var version) && version >= new Version(3, 54, 0),
            $"SQLite must include the 3.54.0 security fixes. Loaded version: {loaded}.");
        Console.WriteLine($"Verified native SQLite {loaded}.");
    }

    internal static void Expect(bool condition, string description)
    {
        if (!condition)
            throw new InvalidOperationException(description);
    }

    internal static Member AddMember(AccountStore store, string email)
    {
        var challenge = store.StartEmailChallenge(email) ??
            throw new InvalidOperationException("The isolated member fixture could not issue a code.");
        return store.ConsumeEmailChallenge(challenge.Token, challenge.Code) ??
            throw new InvalidOperationException("The isolated member fixture could not verify a code.");
    }
}

internal sealed class FixtureClock : TimeProvider
{
    private DateTimeOffset now = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());

    public override DateTimeOffset GetUtcNow() => now;

    public void Advance(TimeSpan duration) => now += duration;
}
