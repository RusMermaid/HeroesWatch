using HeroesWatch.Web.Accounts;

namespace HeroesWatch.ReputationChecks;

internal static class Program
{
    public static async Task Main(string[] args)
    {
        var root = Directory.CreateTempSubdirectory("heroeswatch-reputation-checks-");
        try
        {
            PrivatePathChecks.Run(Path.Combine(root.FullName, "private-paths"));
            await AuthPrivacyChecks.RunAsync(Path.Combine(root.FullName, "auth-privacy"));
            await ReaderChecks.RunAsync();
            await StoreChecks.RunAsync(Path.Combine(root.FullName, "store"));
            await AccountChecks.RunAsync(Path.Combine(root.FullName, "account"));
        }
        finally
        {
            root.Delete(recursive: true);
        }
        Console.WriteLine("Verified public reputation parsing, private account forms, durable awards and refreshes.");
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
