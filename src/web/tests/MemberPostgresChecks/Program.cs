using System.Text.Json;
using HeroesWatch.SecurityChecks;
using HeroesWatch.Web.Accounts;
using Microsoft.Data.Sqlite;
using Npgsql;

namespace HeroesWatch.MemberPostgresChecks;

internal static class Program
{
    internal const string FirstEmail = "fixture-archivist@example.test";
    internal const string SecondEmail = "fixture-editor@example.test";
    internal const string FirstSubject = "synthetic-google-subject-archivist";
    internal const string SecondSubject = "synthetic-google-subject-editor";
    internal const string LinkEmail = "fixture-provider-link@example.test";
    internal const string LinkSubject = "synthetic-google-subject-linked";
    internal const string FirstNickname = "PineArchivist";
    internal const string SecondNickname = "HarbourEditor";
    internal const string PreviousNickname = "MapArchivist";
    internal const string UnicodeNickname = "ÉtoileArchivist";
    internal const string FirstForum = "Pine Archivist";
    internal const string SecondForum = "Harbour Editor & Guide";
    internal const string PrivateForum = "Private Fixture Lookout";
    private const string PostCutoverNickname = "NorthernRunner";
    private const string RetiredNickname = "RetiredLighthouse";
    private const string ExistingRosterEmail = "fixture-existing-roster@example.test";
    private const string ExistingRosterSubject = "synthetic-existing-roster-subject";
    private const string ExistingRosterHandle = "Existing Roster Captain";

    public static async Task Main(string[] args)
    {
        if (args.Length == 3 && args[0] == "seed")
        {
            Seed(args[1], args[2]);
            return;
        }

        if (args.Length is < 3 or > 4)
            throw new ArgumentException("Expected seed|postgres|rollback, synthetic data directory and fixture state path.");
        var state = JsonSerializer.Deserialize<FixtureState>(File.ReadAllText(args[2]))
            ?? throw new InvalidOperationException("Missing synthetic fixture state.");
        if (args is ["postgres", _, _, var appConnectionFile])
        {
            var connectionString = File.ReadAllText(appConnectionFile);
            VerifyConnectionGuards(args[1], connectionString);
            var clock = new RehearsalClock();
            var store = AccountStore.ForPostgreSql(args[1], connectionString, clock: clock, founderMemberId: state.FirstId);
            store.Initialize();
            VerifyPreserved(store, state);
            CheckExistingRosterFollow(store);
            Check(store.ConsumeEmailChallenge(state.PendingToken, state.PendingCode) is not null,
                "An unexpired email code remains usable on the new backend.");
            await ExternalSignInChecks.RunAsync(store, args[1], state, clock);
            await VerifyRuntimeWritesAsync(store, state, args[1], connectionString);
            using var requestDatabase = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(connectionString)
            {
                SearchPath = "pg_catalog,member_private,member_public"
            }.ConnectionString);
            requestDatabase.Open();
            var quotaStore = AccountStore.ForPostgreSql(args[1], connectionString, clock: clock,
                dailyEmailCodeLimit: EmailRequesterChecks.DailyFixtureLimit);
            EmailRequesterChecks.RunStore(quotaStore, requestDatabase, clock);
        }
        else if (args[0] == "rollback" && args.Length == 3)
        {
            var store = new AccountStore(args[1], founderMemberId: state.FirstId);
            store.Initialize();
            VerifyPreserved(store, state);
            Check(store.SignInExternal("Google", LinkSubject, "unrelated-new-email@example.test",
                emailIsTrusted: false).Member?.Email == LinkEmail,
                "The provider added after PostgreSQL cutover survives rollback.");
            Check(store.GetPublicProfileByHandle(PostCutoverNickname)?.Handle == PostCutoverNickname,
                "A PostgreSQL-only profile survives reverse transfer.");
            Check(store.GetReputation(state.SecondId) is
                { UpdatesPaused: true, NextRefreshAt: null, Forum: { QualityPoints: 4, RedStars: 5, IsAuthenticated: true } } &&
                store.GetPublicProfileByHandle(SecondNickname)?.ForumReading is { QualityPoints: 4, RedStars: 5 },
                "The PostgreSQL pause and published forum snapshot survive reverse transfer.");
            Check(store.ConsumeEmailChallenge(state.PendingToken, state.PendingCode) is null,
                "An email challenge consumed after cutover stays consumed after rollback.");
        }
        else
        {
            throw new ArgumentException("Invalid synthetic fixture command.");
        }
        Console.WriteLine($"Member account checks completed for {args[0]}.");
    }

    private static void Seed(string directory, string statePath)
    {
        var store = new AccountStore(directory);
        store.Initialize();
        store.ImportCommunityRoster([new(FirstEmail, FirstForum), new(SecondEmail, SecondForum),
            new("future-roster@example.test", "Future Fixture Sage")]);
        var first = SignIn(store, FirstSubject, FirstEmail);
        var second = SignIn(store, SecondSubject, SecondEmail);
        var mailbox = store.StartEmailChallenge(second.Email)
            ?? throw new InvalidOperationException("Expected a synthetic mailbox proof.");
        var linked = store.CompleteExternalMailboxSignIn(mailbox.Token, mailbox.Code, second.Email, "Yandex", FirstSubject);
        Check(linked?.Member?.Id == second.Id &&
              store.SignInExternal("Yandex", FirstSubject, null, emailIsTrusted: false).Member?.Id == second.Id,
            "Provider names keep otherwise identical synthetic subjects independent.");

        var firstOriginal = store.GetPublicProfileForMember(first.Id)!.Handle;
        var secondOriginal = store.GetPublicProfileForMember(second.Id)!.Handle;
        Check(store.SetNickname(first.Id, PreviousNickname) == NicknameResult.Saved &&
              store.SetNickname(first.Id, UnicodeNickname) == NicknameResult.Saved &&
              store.SetNickname(first.Id, FirstNickname) == NicknameResult.Saved &&
              store.SetNickname(second.Id, SecondNickname) == NicknameResult.Saved,
              "Synthetic member aliases are established.");
        store.SaveCommunityProfile(first.Id, PrivateForum);
        SetForumReading(store, first.Id, FirstForum, -2, 4);
        SetForumReading(store, second.Id, SecondForum, 4, 3);
        store.AwardReputation([new("fixture-award-001", FirstEmail, 50, "Synthetic award"),
            new("fixture-award-002", SecondEmail, -7, "Synthetic correction")]);

        store.ImportCommunityRoster([new(ExistingRosterEmail, ExistingRosterHandle)]);
        var existingRoster = SignIn(store, ExistingRosterSubject, ExistingRosterEmail);
        store.SaveCommunityProfile(existingRoster.Id, "Unverified Roster Shortcut");
        var retired = SignIn(store, "synthetic-retired-subject", "retired@example.test");
        var retiredHandle = store.GetPublicProfileForMember(retired.Id)!.Handle;
        Check(store.SetNickname(retired.Id, RetiredNickname) == NicknameResult.Saved,
            "The retired account owns a vanity address before its alias is reserved.");
        var pending = store.StartEmailChallenge("pending-transfer@example.test")
            ?? throw new InvalidOperationException("Could not seed a synthetic code.");

        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(directory, "accounts.sqlite3"),
            ForeignKeys = true
        }.ToString());
        connection.Open();
        using var seed = connection.CreateCommand();
        seed.CommandText = """
            INSERT INTO member_statuses (member_id, status) VALUES ($first, 'Founder'), ($second, 'Founder');
            UPDATE member_security_notifications SET next_attempt_at = $hold WHERE member_id = $second;
            UPDATE email_issuance SET issued_at = issued_at - 86400 WHERE email = $secondEmail;
            DELETE FROM member_forum_reputation WHERE member_id = $existingRoster;
            DELETE FROM external_logins WHERE member_id = $retired;
            DELETE FROM members WHERE id = $retired;
            INSERT INTO email_issuance (email, issued_at)
                SELECT email, issued_at FROM email_issuance WHERE email = 'pending-transfer@example.test';
            """;
        seed.Parameters.AddWithValue("$first", first.Id);
        seed.Parameters.AddWithValue("$second", second.Id);
        seed.Parameters.AddWithValue("$secondEmail", second.Email);
        seed.Parameters.AddWithValue("$retired", retired.Id);
        seed.Parameters.AddWithValue("$existingRoster", existingRoster.Id);
        seed.Parameters.AddWithValue("$hold", DateTimeOffset.UtcNow.AddDays(1).ToUnixTimeSeconds());
        seed.ExecuteNonQuery();
        File.WriteAllText(statePath, JsonSerializer.Serialize(new FixtureState(first.Id, second.Id,
            firstOriginal, secondOriginal, retiredHandle, pending.Token, pending.Code)));
    }

    private static void VerifyPreserved(AccountStore store, FixtureState state)
    {
        Check(SignIn(store, FirstSubject, "changed-one@example.test").Id == state.FirstId &&
              SignIn(store, SecondSubject, "changed-two@example.test").Id == state.SecondId,
              "Google provider and subject preserve both stable member identities across migration.");
        Check(store.SignInExternal("Yandex", FirstSubject, null, emailIsTrusted: false).Member?.Id == state.SecondId,
            "Other configured providers retain their independent subject bindings.");
        Check(store.FindMember(state.FirstId)?.Email == FirstEmail &&
              store.FindMember(state.SecondId)?.Email == SecondEmail,
              "Mutable provider email claims do not replace verified mailboxes.");
        var first = store.GetPublicProfileByHandle(FirstNickname);
        var second = store.GetPublicProfileByHandle(SecondNickname);
        Check(first is not null && second is not null &&
              store.GetPublicProfileByHandle(state.FirstOriginalHandle) == first &&
              store.GetPublicProfileByHandle(PreviousNickname) == first &&
              store.GetPublicProfileByHandle("e\u0301toilearchivist") == first &&
              store.GetPublicProfileByHandle(state.SecondOriginalHandle) == second &&
              store.GetPublicProfileByHandle(state.RetiredHandle) is null &&
              store.GetPublicProfileByHandle(RetiredNickname) is null,
              "Canonical addresses, previous vanity aliases, generated aliases and retired aliases survive.");
        var connections = store.GetAccountConnections(state.FirstId);
        Check(connections.PrivateShortcut == PrivateForum && connections.PendingInvitation is null &&
              connections.LinkedProviders.SequenceEqual(store.GetLinkedProviders(state.FirstId)) &&
              connections.LinkedProviders.Count > 0, "Settings only report this member’s approved sign-in methods and shortcut.");
        Check(store.GetSavedCommunityProfile(state.FirstId) == PrivateForum &&
              store.GetReputation(state.FirstId) is { LocalPoints: 50, Forum: { QualityPoints: -2, RedStars: 4 } } &&
              store.GetReputation(state.SecondId).LocalPoints == -7,
              "Verified readings, private shortcuts and historic ledger events survive independent of displayed scores.");
    }

    private static void CheckExistingRosterFollow(AccountStore store)
    {
        var existing = SignIn(store, ExistingRosterSubject, ExistingRosterEmail);
        Check(store.GetReputation(existing.Id) is { FollowedHandle: null, HasFollowDecision: false } &&
            store.GetDueVerifiedReputationFollows(32).Contains((existing.Id, ExistingRosterHandle)),
            "A migrated roster consent without a follow decision is eligible for the verified worker.");
        var lease = store.TryBeginReputationRefresh(existing.Id, ExistingRosterHandle, verifiedOnly: true)
            ?? throw new InvalidOperationException("The worker should initialize the migrated roster follow.");
        Check(lease.Handle == ExistingRosterHandle &&
            store.TryBeginReputationRefresh(existing.Id, ExistingRosterHandle, verifiedOnly: true) is null,
            "PostgreSQL initializes the verified handle once and leaves its private bookmark separate.");
        store.FinishReputationRefresh(lease, new(ExistingRosterHandle, 4, 3, IsAuthenticated: true));
    }

    private static async Task VerifyRuntimeWritesAsync(AccountStore store, FixtureState state, string directory,
        string connectionString)
    {
        const string email = "concurrent-otp-fixture@example.test";
        var codes = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ =>
            Task.Run(() => store.StartEmailChallenge(email))));
        var challenge = codes.Single(code => code is not null)!;
        var winners = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ =>
            Task.Run(() => store.ConsumeEmailChallenge(challenge.Token, challenge.Code))));
        var created = winners.Single(member => member is not null)!;
        Check(store.SetNickname(created.Id, RetiredNickname) == NicknameResult.ReservedPublicAddress &&
              store.GetPublicProfileByHandle(RetiredNickname) is null,
              "A retired address remains reserved and its display name cannot be reused.");
        Check(store.SetNickname(created.Id, PostCutoverNickname) == NicknameResult.Saved,
            "Exactly one successful OTP consumption creates a profile after cutover.");
        var peers = await Task.WhenAll(Enumerable.Range(0, 8).Select(index =>
            Task.Run(() => SignIn(store, "synthetic-concurrent-google-subject", $"google-race-{index}@example.test"))));
        Check(peers.Select(member => member.Id).Distinct().Count() == 1,
            "Concurrent first sign-ins bind a provider subject once.");
        var slugWinners = await Task.WhenAll(
            Task.Run(() => store.SetNickname(created.Id, "Harbour Night")),
            Task.Run(() => store.SetNickname(peers[0].Id, "Harbour-Night")));
        var left = store.GetPublicProfileForMember(created.Id);
        var right = store.GetPublicProfileForMember(peers[0].Id);
        Check(slugWinners.Count(result => result == NicknameResult.Saved) == 1 &&
              slugWinners.Count(result => result == NicknameResult.ReservedPublicAddress) == 1 &&
              left is not null && right is not null && (left.Handle == "Harbour-Night") != (right.Handle == "Harbour-Night"),
              "Concurrent colliding public slugs and display aliases retain exactly one owner.");
        Check(store.SetNickname(created.Id, PostCutoverNickname) == NicknameResult.Saved,
            "The new member returns to its previous public alias.");

        await VerifyPausedRefreshAsync(store, state.SecondId, directory, connectionString);
    }

    private static async Task VerifyPausedRefreshAsync(AccountStore store, string memberId, string directory,
        string connectionString)
    {
        var stored = store.GetReputation(memberId);
        var future = new AdvancedClock(stored.NextRefreshAt!.Value.AddSeconds(1));
        var advancedStore = AccountStore.ForPostgreSql(directory, connectionString, clock: future);
        var leases = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ =>
            Task.Run(() => advancedStore.TryBeginReputationRefresh(memberId))));
        var lease = leases.Single(item => item is not null)!;
        var deadline = advancedStore.GetReputation(memberId).NextRefreshAt!.Value;
        Check(advancedStore.SetReputationUpdatesPaused(memberId, true, SecondForum) &&
              !advancedStore.SetReputationUpdatesPaused(memberId, false, FirstForum),
              "PostgreSQL pauses an outstanding lease and rejects a resume for the wrong source.");
        advancedStore.FinishReputationRefresh(lease, new(SecondForum, 99, 9, IsAuthenticated: true));
        var afterRetry = AccountStore.ForPostgreSql(directory, connectionString, new AdvancedClock(deadline));
        Check(afterRetry.GetReputation(memberId) == (stored with { UpdatesPaused = true, NextRefreshAt = null }) &&
              afterRetry.GetPublicProfileForMember(memberId)?.ForumReading == stored.Forum &&
              afterRetry.GetDueVerifiedReputationFollows(32).All(row => row.MemberId != memberId) &&
              afterRetry.TryBeginReputationRefresh(memberId, SecondForum, verifiedOnly: true) is null &&
              afterRetry.TryBeginReputationRefresh(memberId) is null,
              "Another store instance sees a paused PostgreSQL reading even when both refresh paths would be due.");
        Check(advancedStore.SetReputationUpdatesPaused(memberId, false, SecondForum) &&
              advancedStore.GetReputation(memberId).NextRefreshAt == deadline &&
              advancedStore.TryBeginReputationRefresh(memberId) is null,
              "Resuming a PostgreSQL follow retains the original lease deadline.");
        advancedStore.FinishReputationRefresh(lease, null);
        var resumed = afterRetry.TryBeginReputationRefresh(memberId, SecondForum, verifiedOnly: true)
            ?? throw new InvalidOperationException("The resumed follow should be eligible at its previous deadline.");
        afterRetry.FinishReputationRefresh(resumed, new(SecondForum, 4, 5, IsAuthenticated: true));
        Check(afterRetry.TryBeginReputationRefresh(memberId) is null &&
              afterRetry.GetReputation(memberId).Forum is { QualityPoints: 4, RedStars: 5 } &&
              afterRetry.SetReputationUpdatesPaused(memberId, true, SecondForum),
              "After an explicit resume, PostgreSQL records independent new stars and can pause the updated reading.");
    }

    internal static Member SignIn(AccountStore store, string subject, string email) =>
        store.SignInExternal("Google", subject, email, emailIsTrusted: true) is
            { Status: ExternalLoginStatus.SignedIn, Member: { } member }
            ? member : throw new InvalidOperationException("Expected a synthetic Google member.");

    private static void VerifyConnectionGuards(string directory, string connectionString)
    {
        var wrongDatabase = new NpgsqlConnectionStringBuilder(connectionString) { Database = "postgres" };
        var wrongRole = new NpgsqlConnectionStringBuilder(connectionString) { Username = "heroeswatch_members_migrator" };
        var insecureTcp = new NpgsqlConnectionStringBuilder(connectionString) { Host = "127.0.0.1", SslMode = SslMode.Disable };
        var mixedHosts = new NpgsqlConnectionStringBuilder(connectionString);
        mixedHosts.Host += ",127.0.0.1";
        foreach (var invalid in new[] { wrongDatabase, wrongRole, insecureTcp, mixedHosts })
        {
            try
            {
                AccountStore.ForPostgreSql(directory, invalid.ConnectionString);
            }
            catch (InvalidOperationException)
            {
                continue;
            }
            throw new InvalidOperationException("The PostgreSQL member provider accepted an invalid connection configuration.");
        }
    }

    private static void SetForumReading(AccountStore store, string memberId, string handle, int points, int stars)
    {
        Check(store.SetReputationFollow(memberId, handle), "Expected an approved synthetic forum source.");
        var lease = store.TryBeginReputationRefresh(memberId)
            ?? throw new InvalidOperationException("Expected a synthetic forum refresh lease.");
        store.FinishReputationRefresh(lease, new PublicForumReputation(handle, points, stars, IsAuthenticated: true));
    }

    internal static void Check(bool condition, string description)
    {
        if (!condition)
            throw new InvalidOperationException(description);
    }

    private sealed class AdvancedClock(DateTimeOffset time) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => time;
    }
}

internal sealed record FixtureState(string FirstId, string SecondId, string FirstOriginalHandle, string SecondOriginalHandle,
    string RetiredHandle, string PendingToken, string PendingCode);

internal sealed class RehearsalClock : TimeProvider
{
    private long offsetTicks;

    public override DateTimeOffset GetUtcNow() =>
        TimeProvider.System.GetUtcNow().AddTicks(Interlocked.Read(ref offsetTicks));

    internal void Advance(TimeSpan duration) => Interlocked.Add(ref offsetTicks, duration.Ticks);
}
