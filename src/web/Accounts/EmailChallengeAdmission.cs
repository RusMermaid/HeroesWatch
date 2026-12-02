using System.Data.Common;
using System.Globalization;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;

namespace HeroesWatch.Web.Accounts;

public sealed partial class AccountStore
{
    private const int CodeAttempts = 5;
    private const int ResendSeconds = 60;
    private const int HourSeconds = 3600;
    private const int DaySeconds = 24 * HourSeconds;
    internal const int DailyBucketSeconds = 300;
    private const int PerAddressHourlyLimit = 5;
    internal const int PerRequesterHourlyLimit = 6;
    internal const int AnonymousHourlyLimit = 180;
    internal const int NonStepUpHourlyLimit = 224;
    internal const int GlobalHourlyLimit = 240;
    private const int CleanupBatchSize = 256;

    private readonly int? dailyEmailCodeLimit;
    private long addressOrRequesterDenials;
    private long reservedBudgetDenials;
    private long globalBudgetDenials;

    private enum EmailAdmissionTier { Anonymous, Returning, StepUp }

    public EmailChallenge? StartEmailChallenge(string email, DateTimeOffset? pendingDeadline = null) =>
        StartEmailChallenge(email, requesterKey: null, pendingDeadline: pendingDeadline);

    internal EmailChallenge? StartEmailChallenge(string email, string? requesterKey,
        DateTimeOffset? pendingDeadline = null, string? returningMemberId = null, string? stepUpAccountId = null,
        string? stepUpSessionId = null)
    {
        var address = NormalizeEmail(email);
        if (address is null || requesterKey is not null && !EmailRequester.IsKey(requesterKey))
            return null;

        using var connection = Open();
        using var transaction = BeginWrite(connection);
        var now = clock.GetUtcNow().ToUnixTimeSeconds();
        var expiry = Math.Min(now + SignInLifetime.Seconds, pendingDeadline?.ToUnixTimeSeconds() ?? long.MaxValue);
        if (expiry <= now)
            return null;

        var tier = ResolveEmailAdmissionTier(connection, transaction, address, requesterKey, returningMemberId,
            stepUpAccountId, stepUpSessionId, now);
        if (tier is null || !HasEmailBudget(connection, transaction, address, requesterKey, tier.Value, now))
            return null;

        var token = RandomNumberGenerator.GetBytes(32);
        var code = RandomNumberGenerator.GetInt32(100_000_000).ToString("D8", CultureInfo.InvariantCulture);
        using var insert = Command(connection, transaction, """
            INSERT INTO email_issuance (email, issued_at, requester_key, admission_tier)
            VALUES (@email, @now, @requester, @tier);
            INSERT INTO email_challenges (token_hash, code_hash, email, expires_at, attempts_left)
            VALUES (@token_hash, @code_hash, @email, @expiry, @attempts);
            """, ("@email", address), ("@now", now), ("@requester", requesterKey), ("@tier", (int)tier.Value),
            ("@token_hash", SHA256.HashData(token)), ("@code_hash", DigestCode(token, code)),
            ("@expiry", expiry), ("@attempts", CodeAttempts));
        insert.ExecuteNonQuery();
        if (dailyEmailCodeLimit.HasValue)
            RecordDailyEmailAdmission(connection, transaction, tier.Value, now);
        transaction.Commit();
        return new EmailChallenge(Convert.ToHexStringLower(token), code, address, DateTimeOffset.FromUnixTimeSeconds(expiry));
    }

    private static EmailAdmissionTier? ResolveEmailAdmissionTier(DbConnection connection, DbTransaction transaction,
        string address, string? requesterKey, string? returningMemberId, string? stepUpAccountId,
        string? stepUpSessionId, long now)
    {
        if (stepUpAccountId is not null || stepUpSessionId is not null)
        {
            if (requesterKey is null || stepUpAccountId is null || HashSessionSecret(stepUpSessionId) is not { } hash)
                return null;

            // Use the same write gate as session revocation so a revoked session cannot reserve delivery.
            using var active = Command(connection, transaction, $"""
                SELECT EXISTS (
                    SELECT 1 FROM member_sessions WHERE {ActiveSession}
                      AND member_id IN (SELECT id FROM members WHERE email = @email)
                );
                """, ("@member", stepUpAccountId), ("@hash", hash), ("@email", address), ("@now", now),
                ("@idle_cutoff", now - (long)SessionIdleLifetime.TotalSeconds));
            return Convert.ToBoolean(active.ExecuteScalar(), CultureInfo.InvariantCulture)
                ? EmailAdmissionTier.StepUp : null;
        }

        if (returningMemberId is not null && requesterKey is not null)
        {
            using var verified = Command(connection, transaction, """
                SELECT EXISTS (SELECT 1 FROM members WHERE id = @member AND email = @email);
                """, ("@member", returningMemberId), ("@email", address));
            if (Convert.ToBoolean(verified.ExecuteScalar(), CultureInfo.InvariantCulture))
                return EmailAdmissionTier.Returning;
        }

        return EmailAdmissionTier.Anonymous;
    }

    private bool HasEmailBudget(DbConnection connection, DbTransaction transaction, string address,
        string? requesterKey, EmailAdmissionTier tier, long now)
    {
        // Include exactly one rolling hour. Physical cleanup runs independently and can lag without affecting quotas.
        using var budget = Command(connection, transaction, """
            SELECT COUNT(*),
                   COUNT(CASE WHEN admission_tier = 0 THEN 1 END),
                   COUNT(CASE WHEN admission_tier < 2 THEN 1 END),
                   COUNT(CASE WHEN email = @email THEN 1 END),
                   MAX(CASE WHEN email = @email THEN issued_at END),
                   COUNT(CASE WHEN requester_key = @requester THEN 1 END)
            FROM email_issuance
            WHERE issued_at > @hour_ago;
            """, ("@email", address), ("@requester", requesterKey), ("@hour_ago", now - HourSeconds));
        using var counts = budget.ExecuteReader();
        counts.Read();
        if (counts.GetInt64(3) >= PerAddressHourlyLimit ||
            !counts.IsDBNull(4) && counts.GetInt64(4) > now - ResendSeconds ||
            counts.GetInt64(5) >= PerRequesterHourlyLimit)
        {
            Interlocked.Increment(ref addressOrRequesterDenials);
            return false;
        }

        if (!HasTierCapacity(counts, tier, GlobalHourlyLimit, AnonymousHourlyLimit, NonStepUpHourlyLimit))
            return false;
        counts.Close();
        return dailyEmailCodeLimit is not { } limit || HasDailyEmailBudget(connection, transaction, tier, now, limit);
    }

    private bool HasDailyEmailBudget(DbConnection connection, DbTransaction transaction, EmailAdmissionTier tier,
        long now, int limit)
    {
        // Count the earliest partial bucket in full, so rounding never exceeds the operator's rolling-day ceiling.
        using var budget = Command(connection, transaction, """
            SELECT COALESCE(SUM(issued_count), 0),
                   COALESCE(SUM(CASE WHEN admission_tier = 0 THEN issued_count END), 0),
                   COALESCE(SUM(CASE WHEN admission_tier < 2 THEN issued_count END), 0)
            FROM email_daily_admission WHERE bucket_start >= @earliest;
            """, ("@earliest", DailyBucket(now - DaySeconds)));
        using var counts = budget.ExecuteReader();
        counts.Read();
        return HasTierCapacity(counts, tier, limit, limit * 3 / 4, limit * 9 / 10);
    }

    private bool HasTierCapacity(DbDataReader counts, EmailAdmissionTier tier, int globalLimit,
        int anonymousLimit, int nonStepUpLimit)
    {
        if (counts.GetInt64(0) >= globalLimit)
        {
            Interlocked.Increment(ref globalBudgetDenials);
            return false;
        }

        // A disposable browser cookie cannot open the reserved pools. Returning browsers prove a previous
        // sign-in on the target account, while the innermost reserve requires a currently active session.
        if (tier == EmailAdmissionTier.Anonymous && counts.GetInt64(1) >= anonymousLimit ||
            tier != EmailAdmissionTier.StepUp && counts.GetInt64(2) >= nonStepUpLimit)
        {
            Interlocked.Increment(ref reservedBudgetDenials);
            return false;
        }

        return true;
    }

    private static void RecordDailyEmailAdmission(DbConnection connection, DbTransaction transaction,
        EmailAdmissionTier tier, long now)
    {
        using var record = Command(connection, transaction, """
            INSERT INTO email_daily_admission (bucket_start, admission_tier, issued_count)
            VALUES (@bucket, @tier, 1)
            ON CONFLICT (bucket_start, admission_tier) DO UPDATE
            SET issued_count = email_daily_admission.issued_count + 1;
            """, ("@bucket", DailyBucket(now)), ("@tier", (int)tier));
        record.ExecuteNonQuery();
    }

    internal static long DailyBucket(long seconds) => seconds - seconds % DailyBucketSeconds;

    internal void SweepExpiredEmailData()
    {
        var now = clock.GetUtcNow().ToUnixTimeSeconds();
        using var connection = Open();
        using var transaction = BeginWrite(connection);
        // This legacy table permits identical rows, so target individual rows rather than an email/time pair.
        var issuanceLocator = connection is SqliteConnection ? "rowid" : "ctid";
        using var cleanup = Command(connection, transaction, $"""
            DELETE FROM email_challenges WHERE token_hash IN (
                SELECT token_hash FROM email_challenges WHERE expires_at <= @now ORDER BY expires_at LIMIT @batch
            );
            DELETE FROM email_issuance WHERE {issuanceLocator} IN (
                SELECT {issuanceLocator} FROM email_issuance WHERE issued_at <= @hour_ago ORDER BY issued_at LIMIT @batch
            );
            DELETE FROM email_daily_admission WHERE (bucket_start, admission_tier) IN (
                SELECT bucket_start, admission_tier FROM email_daily_admission
                WHERE bucket_start < @earliest ORDER BY bucket_start, admission_tier LIMIT @batch
            );
            """, ("@now", now), ("@hour_ago", now - HourSeconds), ("@batch", CleanupBatchSize),
            ("@earliest", DailyBucket(now - DaySeconds)));
        cleanup.ExecuteNonQuery();
        transaction.Commit();
    }

    internal (long Local, long Reserved, long Global) TakeEmailAdmissionDenials() =>
        (Interlocked.Exchange(ref addressOrRequesterDenials, 0),
         Interlocked.Exchange(ref reservedBudgetDenials, 0),
         Interlocked.Exchange(ref globalBudgetDenials, 0));
}
