using System.Data.Common;
using System.Globalization;
using System.Security.Cryptography;
using HeroesWatch.Web.Accounts;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.FileProviders;

namespace HeroesWatch.SecurityChecks;

internal static class EmailRequesterChecks
{
    private const string RequesterCookie = "__Host-HeroesWatch.EmailRequester";
    private const string ReturningCookie = "__Host-HeroesWatch.EmailReturning";
    private const string Prefix = "quota-fixture-";
    internal const int DailyFixtureLimit = 80;

    internal static void RunBrowser(string directory)
    {
        var keys = Directory.CreateDirectory(directory);
        var clock = new BrowserClock();
        var provider = DataProtectionProvider.Create(keys);
        var environment = new ProductionEnvironment();
        var requester = new EmailRequester(provider, environment, clock);
        var member = Guid.NewGuid().ToString("N");

        var response = Page();
        var key = requester.Start(response);
        Expect(requester.Start(response) == key, "One request must reuse its issued browser key.");
        requester.MarkReturningMember(response, member);
        var budget = ResponseCookie(response, RequesterCookie);
        var returning = ResponseCookie(response, ReturningCookie);
        Expect(!budget.Contains(key, StringComparison.Ordinal) && !returning.Contains(member, StringComparison.Ordinal),
            "The requester key and account ID must be protected in the browser.");
        var persisted = new EmailRequester(DataProtectionProvider.Create(keys), environment, clock);
        var laterRequest = Page(budget, returning);
        Expect(persisted.Start(laterRequest) == key && persisted.ReturningMemberId(laterRequest) == member,
            "The service restart must preserve valid protected requester and returning cookies.");
        Expect(persisted.Start(Page(RequesterCookie + "=invalid-payload")) != key &&
               persisted.ReturningMemberId(Page(returning: budget.Replace(RequesterCookie, ReturningCookie))) is null,
            "Corrupted cookies and cookies protected for a different purpose must be rejected.");

        clock.Now += TimeSpan.FromHours(2);
        Expect(persisted.Start(Page(budget)) != key && persisted.ReturningMemberId(Page(returning: returning)) == member,
            "The rate cookie must expire independently of the returning-browser hint.");
        clock.Now += TimeSpan.FromDays(7);
        Expect(persisted.ReturningMemberId(Page(returning: returning)) is null,
            "An expired returning-browser hint cannot reserve delivery.");
    }

    internal static void RunStore(AccountStore store, DbConnection connection, TimeProvider clock)
    {
        var baselineDaily = ReadDaily(connection);
        var keyA = Key();
        var keyB = Key();
        var other = store.SignInExternal("Google", Prefix + "member-b", Address("returning-b"), emailIsTrusted: true).Member!;
        var member = store.SignInExternal("Google", Prefix + "member-a", Address("returning-a"), emailIsTrusted: true).Member!;
        var retiring = store.SignInExternal("Google", Prefix + "member-c", Address("returning-c"), emailIsTrusted: true).Member!;
        var session = store.CreateMemberSession(member.Id);
        var retiringSession = store.CreateMemberSession(retiring.Id);
        var otherSession = store.CreateMemberSession(other.Id);
        var now = clock.GetUtcNow().ToUnixTimeSeconds();
        try
        {
            for (var index = 0; index < AccountStore.PerRequesterHourlyLimit - 1; index++)
            {
                var address = Address("browser-a-" + index);
                Expect(store.StartEmailChallenge(address, requesterKey: keyA) is not null,
                    "An available browser quota accepts an otherwise available recipient.");
                if (index == 0)
                    Expect(store.StartEmailChallenge(address, requesterKey: keyB) is null,
                        "Changing browser does not bypass the recipient cooldown.");
            }
            var race = Task.WhenAll(
                Task.Run(() => store.StartEmailChallenge(Address("race-a"), requesterKey: keyA)),
                Task.Run(() => store.StartEmailChallenge(Address("race-b"), requesterKey: keyA)))
                .GetAwaiter().GetResult();
            Expect(race.Count(challenge => challenge is not null) == 1,
                "Two recipients requested at once share the last slot for the same browser.");
            var blocked = Address("next-recipient");
            Expect(store.StartEmailChallenge(blocked, requesterKey: keyA) is null,
                "Changing recipient does not bypass the browser quota.");
            var deliverable = store.StartEmailChallenge(blocked, requesterKey: keyB)
                ?? throw new InvalidOperationException("Another browser must have its own quota.");

            var expired = Address("expired");
            var young = Address("unexpired");
            var oldToken = RandomNumberGenerator.GetBytes(32);
            var youngToken = RandomNumberGenerator.GetBytes(32);
            using var expiredRows = Command(connection, """
                INSERT INTO email_issuance (email, issued_at, requester_key, admission_tier)
                VALUES (@expired, @hour_ago, @requester, 0), (@expired, @hour_ago, @requester, 0);
                INSERT INTO email_challenges (token_hash, code_hash, email, expires_at, attempts_left)
                VALUES (@old_token, @digest, @expired, @now, 5), (@young_token, @digest, @young, @later, 5);
                """, ("@expired", expired), ("@hour_ago", now - 3600), ("@requester", Key()),
                ("@old_token", oldToken), ("@young_token", youngToken), ("@digest", RandomNumberGenerator.GetBytes(32)),
                ("@young", young), ("@now", now), ("@later", now + 300));
            expiredRows.ExecuteNonQuery();
            store.SweepExpiredEmailData();
            Expect(Count(connection, "SELECT count(*) FROM email_issuance WHERE email = @address;", expired) == 0 &&
                   Count(connection, "SELECT count(*) FROM email_challenges WHERE email = @address;", expired) == 0 &&
                   Count(connection, "SELECT count(*) FROM email_challenges WHERE email = @address;", young) == 1,
                "An idle sweep purges all expired copies and keeps a still-usable challenge.");

            SeedAtCap(connection, now, 0, AccountStore.AnonymousHourlyLimit, "admission_tier = 0");
            Expect(store.StartEmailChallenge(member.Email, requesterKey: Key()) is null &&
                   store.StartEmailChallenge(member.Email, requesterKey: Key(), returningMemberId: other.Id) is null,
                "An entered email or another member's hint cannot reserve delivery.");
            Expect(store.StartEmailChallenge(member.Email, requesterKey: Key(), returningMemberId: member.Id) is not null,
                "A previously verified browser can spend the returning-member reserve.");

            SeedAtCap(connection, now, 1, AccountStore.NonStepUpHourlyLimit, "admission_tier < 2");
            Expect(store.StartEmailChallenge(other.Email, requesterKey: Key(), returningMemberId: other.Id) is null &&
                   store.StartEmailChallenge(other.Email, requesterKey: Key(),
                       stepUpAccountId: other.Id, stepUpSessionId: session.Token) is null,
                "A returning browser or another member's session cannot spend the authenticated reserve.");
            store.RevokeMemberSession(retiring.Id, retiringSession.Token);
            Expect(store.StartEmailChallenge(retiring.Email, requesterKey: Key(),
                       stepUpAccountId: retiring.Id, stepUpSessionId: retiringSession.Token) is null &&
                   store.StartEmailChallenge(other.Email, requesterKey: Key(),
                       stepUpAccountId: other.Id, stepUpSessionId: otherSession.Token) is not null,
                "Only an active session for the recipient's account can spend the authenticated reserve.");

            SeedAtCap(connection, now, 2, AccountStore.GlobalHourlyLimit, "TRUE");
            var restarted = store.CreateMemberSession(retiring.Id);
            Expect(store.StartEmailChallenge(retiring.Email, requesterKey: Key(),
                       stepUpAccountId: retiring.Id, stepUpSessionId: restarted.Token) is null &&
                   store.StartEmailChallenge(Address("site-cap"), requesterKey: Key()) is null,
                "Global issuance stays bounded even with new browser IDs or valid sessions.");
            Expect(store.ConsumeEmailChallenge(deliverable.Token, deliverable.Code)?.Email == blocked,
                "Exhausted issuance budgets must not block redemption.");
            var denials = store.TakeEmailAdmissionDenials();
            Expect(denials is { Local: >= 2, Reserved: >= 3, Global: >= 1 } &&
                   store.TakeEmailAdmissionDenials() == (0, 0, 0),
                "Admission reports are aggregate and drain once per reporting interval.");
        }
        finally
        {
            using var cleanup = Command(connection, """
                DELETE FROM email_challenges WHERE email LIKE @pattern;
                DELETE FROM email_issuance WHERE email LIKE @pattern;
                """, ("@pattern", Prefix + "%"));
            cleanup.ExecuteNonQuery();
        }

        try
        {
            CheckDailyBudget(store, connection, now, member, other, retiring);
        }
        finally
        {
            using var cleanup = Command(connection, """
                DELETE FROM email_challenges WHERE email LIKE @pattern;
                DELETE FROM email_issuance WHERE email LIKE @pattern;
                """, ("@pattern", Prefix + "%"));
            cleanup.ExecuteNonQuery();
            RestoreBaselineDaily(connection, baselineDaily);
        }
    }

    private static void CheckDailyBudget(AccountStore store, DbConnection connection, long now,
        Member returning, Member stepUp, Member extra)
    {
        var oldest = AccountStore.DailyBucket(now - 24 * 3600);
        var expired = oldest - AccountStore.DailyBucketSeconds;
        using var stale = Command(connection, """
            INSERT INTO email_daily_admission (bucket_start, admission_tier, issued_count)
            VALUES (@bucket, 0, @count);
            """, ("@bucket", expired), ("@count", DailyFixtureLimit));
        stale.ExecuteNonQuery();
        Expect(store.StartEmailChallenge(Address("fresh-bucket"), requesterKey: Key()) is not null,
            "An expired daily bucket is excluded even before cleanup runs.");

        SeedDailyAtCap(connection, oldest, 0, 60, "admission_tier = 0");
        Expect(store.StartEmailChallenge(Address("daily-anonymous-cap"), requesterKey: Key()) is null &&
               store.StartEmailChallenge(returning.Email, requesterKey: Key(), returningMemberId: returning.Id) is not null,
            "Daily use includes the oldest partial bucket and reserves returning-browser capacity.");

        SeedDailyAtCap(connection, oldest, 1, 72, "admission_tier < 2");
        var active = store.CreateMemberSession(stepUp.Id);
        Expect(store.StartEmailChallenge(extra.Email, requesterKey: Key(), returningMemberId: extra.Id) is null &&
               store.StartEmailChallenge(stepUp.Email, requesterKey: Key(), stepUpAccountId: stepUp.Id,
                   stepUpSessionId: active.Token) is not null,
            "The daily budget saves capacity for verified, signed-in requests.");

        SeedDailyAtCap(connection, oldest, 2, DailyFixtureLimit, "TRUE");
        var secondSession = store.CreateMemberSession(extra.Id);
        Expect(store.StartEmailChallenge(extra.Email, requesterKey: Key(), stepUpAccountId: extra.Id,
                   stepUpSessionId: secondSession.Token) is null,
            "The daily ceiling applies even to verified signed-in sessions.");

        store.SweepExpiredEmailData();
        var remaining = ReadDaily(connection);
        Expect(remaining.Keys.Count(key => key.Bucket == oldest) == 3 &&
               remaining.Keys.All(key => key.Bucket != expired),
            "The periodic sweep removes old aggregate buckets and keeps the oldest partial bucket.");
    }

    private static void SeedDailyAtCap(DbConnection connection, long oldest, int tier, int maximum, string budgetClause)
    {
        using var count = Command(connection, "SELECT COALESCE(SUM(issued_count), 0) FROM email_daily_admission " +
            "WHERE bucket_start >= @oldest AND " + budgetClause + ";", ("@oldest", oldest));
        var needed = maximum - Convert.ToInt32(count.ExecuteScalar(), CultureInfo.InvariantCulture);
        Expect(needed > 0, "The fixture needs spare daily capacity before seeding.");
        using var seed = Command(connection, """
            INSERT INTO email_daily_admission (bucket_start, admission_tier, issued_count)
            VALUES (@bucket, @tier, @needed);
            """, ("@bucket", oldest), ("@tier", tier), ("@needed", needed));
        seed.ExecuteNonQuery();
    }

    private static Dictionary<(long Bucket, int Tier), int> ReadDaily(DbConnection connection)
    {
        using var list = Command(connection, "SELECT bucket_start, admission_tier, issued_count FROM email_daily_admission;");
        using var rows = list.ExecuteReader();
        var counts = new Dictionary<(long, int), int>();
        while (rows.Read())
            counts.Add((rows.GetInt64(0), rows.GetInt32(1)), rows.GetInt32(2));
        return counts;
    }

    private static void RestoreBaselineDaily(DbConnection connection, Dictionary<(long Bucket, int Tier), int> baseline)
    {
        var current = ReadDaily(connection);
        using var transaction = connection.BeginTransaction();
        foreach (var key in current.Keys.Except(baseline.Keys))
        {
            using var remove = Command(connection, "DELETE FROM email_daily_admission WHERE bucket_start = @bucket AND admission_tier = @tier;",
                ("@bucket", key.Bucket), ("@tier", key.Tier));
            remove.Transaction = transaction;
            remove.ExecuteNonQuery();
        }

        foreach (var (key, issued) in baseline.Where(entry => current.GetValueOrDefault(entry.Key) != entry.Value))
        {
            using var restore = Command(connection, """
                INSERT INTO email_daily_admission (bucket_start, admission_tier, issued_count)
                VALUES (@bucket, @tier, @issued)
                ON CONFLICT (bucket_start, admission_tier) DO UPDATE SET issued_count = excluded.issued_count;
                """, ("@bucket", key.Bucket), ("@tier", key.Tier), ("@issued", issued));
            restore.Transaction = transaction;
            restore.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    private static void SeedAtCap(DbConnection connection, long now, int tier, int maximum, string budgetClause)
    {
        using var count = Command(connection, "SELECT COUNT(*) FROM email_issuance WHERE issued_at > @cutoff AND " +
            budgetClause + ";", ("@cutoff", now - 3600));
        var needed = maximum - Convert.ToInt32(count.ExecuteScalar(), CultureInfo.InvariantCulture);
        Expect(needed > 0, "The fixture needs spare quota before seeding.");
        using var seed = Command(connection, """
            WITH RECURSIVE slots(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM slots WHERE n < @needed)
            INSERT INTO email_issuance (email, issued_at, admission_tier)
            SELECT @prefix || n || '@example.test', @now, @tier FROM slots;
            """, ("@needed", needed), ("@prefix", Prefix + "seed-" + tier + "-"), ("@now", now), ("@tier", tier));
        seed.ExecuteNonQuery();
    }

    private static long Count(DbConnection connection, string sql, string address)
    {
        using var command = Command(connection, sql, ("@address", address));
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    private static DbCommand Command(DbConnection connection, string sql, params (string Name, object Value)[] parameters)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            var parameter = command.CreateParameter();
            parameter.ParameterName = name;
            parameter.Value = value;
            command.Parameters.Add(parameter);
        }
        return command;
    }

    private static string Address(string part) => Prefix + part + "@example.test";
    private static string Key() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));

    private static DefaultHttpContext Page(string? budget = null, string? returning = null)
    {
        var context = new DefaultHttpContext();
        context.Request.Scheme = "https";
        context.Request.Headers.Cookie = string.Join("; ", new[] { budget, returning }.OfType<string>());
        return context;
    }

    private static string ResponseCookie(HttpContext response, string name)
    {
        var cookie = response.Response.Headers.SetCookie.Single(value => value!.StartsWith(name + "=", StringComparison.Ordinal))!;
        Expect(cookie.Contains("; secure", StringComparison.OrdinalIgnoreCase) &&
               cookie.Contains("; httponly", StringComparison.OrdinalIgnoreCase) &&
               cookie.Contains("; path=/", StringComparison.OrdinalIgnoreCase),
            "The protected requester and returning hints use secure host-only cookies.");
        return cookie[..cookie.IndexOf(';')];
    }

    private static void Expect(bool success, string explanation)
    {
        if (!success)
            throw new InvalidOperationException(explanation);
    }

    private sealed class BrowserClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class ProductionEnvironment : IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = "HeroesWatch.SecurityChecks";
        public string EnvironmentName { get; set; } = Environments.Production;
        public string ContentRootPath { get; set; } = "";
        public string WebRootPath { get; set; } = "";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
    }
}
