using System.Globalization;
using System.Text;
using Microsoft.Data.Sqlite;

namespace HeroesWatch.Web.Accounts;

public sealed record ForumReputationSnapshot(string Handle, int QualityPoints, int RedStars, DateTimeOffset CapturedAt);

public sealed record MemberReputation(long LocalPoints, string? FollowedHandle, ForumReputationSnapshot? Forum,
    DateTimeOffset? LastFailureAt, DateTimeOffset? NextRefreshAt)
{
    public long? TotalPoints => FollowedHandle is null ? LocalPoints
        : Forum is { } snapshot ? checked(LocalPoints + snapshot.QualityPoints) : null;
}

public sealed record ReputationRefreshLease(string MemberId, string Handle, string Token);
public sealed record ReputationAward(string EventId, string Email, int Points, string Reason);

public sealed partial class AccountStore
{
    private const int RefreshAfterSuccess = 24 * 60 * 60;
    private const int RefreshAfterFailure = 60 * 60;
    private const string ClearForumData = """
        followed_handle = NULL, quality_points = NULL, red_stars = NULL, captured_at = NULL,
        failed_at = NULL, lease_token = NULL
        """;

    private static void InitializeReputation(SqliteConnection connection, SqliteTransaction transaction)
    {
        using var schema = Command(connection, transaction, """
            CREATE TABLE IF NOT EXISTS member_forum_reputation (
                member_id TEXT PRIMARY KEY NOT NULL REFERENCES members(id) ON DELETE CASCADE,
                followed_handle TEXT,
                quality_points INTEGER,
                red_stars INTEGER CHECK(red_stars >= 0),
                captured_at INTEGER,
                failed_at INTEGER,
                next_attempt_at INTEGER NOT NULL DEFAULT 0,
                lease_token TEXT
            );
            CREATE TABLE IF NOT EXISTS reputation_awards (
                event_id TEXT PRIMARY KEY NOT NULL,
                member_id TEXT NOT NULL REFERENCES members(id),
                points INTEGER NOT NULL CHECK(points <> 0),
                reason TEXT NOT NULL,
                awarded_at INTEGER NOT NULL
            );
            CREATE INDEX IF NOT EXISTS awards_by_member ON reputation_awards(member_id);
            """);
        schema.ExecuteNonQuery();
        // A previous application version may have edited a bookmark during a rollback.
        WithdrawIneligibleFollows(connection, transaction, null);
    }

    public MemberReputation GetReputation(string memberId)
    {
        using var connection = Open();
        using var query = Command(connection, null, """
            SELECT (SELECT COALESCE(SUM(points), 0) FROM reputation_awards WHERE member_id = m.id),
                   f.followed_handle, f.quality_points, f.red_stars, f.captured_at, f.failed_at, f.next_attempt_at
            FROM members AS m LEFT JOIN member_forum_reputation AS f ON f.member_id = m.id
            WHERE m.id = $id;
            """, ("$id", memberId));
        using var reader = query.ExecuteReader();
        if (!reader.Read())
            throw new InvalidOperationException("The member account could not be found.");

        var local = reader.GetInt64(0);
        if (reader.IsDBNull(1))
            return new(local, null, null, null, null);
        var handle = reader.GetString(1);
        var snapshot = reader.IsDBNull(4) ? null : new ForumReputationSnapshot(handle, reader.GetInt32(2),
            reader.GetInt32(3), DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(4)));
        var next = reader.GetInt64(6);
        return new(local, handle, snapshot,
            reader.IsDBNull(5) ? null : DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(5)),
            next == 0 ? null : DateTimeOffset.FromUnixTimeSeconds(next));
    }

    public bool SetReputationFollow(string memberId, string? handle)
    {
        if (handle is not null && !CommunityReputationReader.CanReadHandle(handle))
            return false;
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        using var eligible = Command(connection, transaction, """
            SELECT 1 FROM members AS m WHERE m.id = $id AND (
                $handle IS NULL
                OR EXISTS (SELECT 1 FROM community_roster WHERE claimed_member_id = m.id AND handle = $handle)
                OR EXISTS (SELECT 1 FROM saved_community_profiles WHERE member_id = m.id AND handle = $handle)
            );
            """, ("$id", memberId), ("$handle", handle));
        if (eligible.ExecuteScalar() is null)
            return false;
        SetFollow(connection, transaction, memberId, handle);
        transaction.Commit();
        return true;
    }

    private static bool FollowFromOnboarding(SqliteConnection connection, SqliteTransaction transaction,
        string memberId, string nickname, string? expectedHandle)
    {
        using var source = Command(connection, transaction, """
            SELECT r.handle, s.handle FROM members AS m
            LEFT JOIN community_roster AS r ON r.claimed_member_id = m.id
            LEFT JOIN saved_community_profiles AS s ON s.member_id = m.id
            WHERE m.id = $id;
            """, ("$id", memberId));
        string? bookmark;
        using (var reader = source.ExecuteReader())
        {
            if (!reader.Read() || !reader.IsDBNull(0))
                return false;
            bookmark = reader.IsDBNull(1) ? null : reader.GetString(1);
        }
        var handle = bookmark ?? nickname;
        if (handle != (expectedHandle ?? nickname) || !CommunityReputationReader.CanReadHandle(handle))
            return false;
        if (bookmark is null)
            WriteSavedProfile(connection, transaction, memberId, handle);
        SetFollow(connection, transaction, memberId, handle);
        return true;
    }

    private static void SetFollow(SqliteConnection connection, SqliteTransaction transaction, string id, string? handle)
    {
        // Keep the per-member retry deadline through switches and withdrawal. Old leases and snapshots are discarded.
        if (handle is null)
        {
            using var clear = Command(connection, transaction,
                $"UPDATE member_forum_reputation SET {ClearForumData} WHERE member_id = $id AND followed_handle IS NOT NULL;",
                ("$id", id));
            clear.ExecuteNonQuery();
            return;
        }
        using var follow = Command(connection, transaction, """
            INSERT INTO member_forum_reputation (member_id, followed_handle) VALUES ($id, $handle)
            ON CONFLICT(member_id) DO UPDATE SET followed_handle = excluded.followed_handle,
                quality_points = NULL, red_stars = NULL, captured_at = NULL, failed_at = NULL, lease_token = NULL
            WHERE member_forum_reputation.followed_handle IS NOT excluded.followed_handle;
            """, ("$id", id), ("$handle", handle));
        follow.ExecuteNonQuery();
    }

    private static void WithdrawIneligibleFollows(SqliteConnection connection, SqliteTransaction transaction, string? id)
    {
        var scope = id is null ? "" : " AND f.member_id = $id";
        using var clear = Command(connection, transaction, $"""
            UPDATE member_forum_reputation AS f SET {ClearForumData} WHERE f.followed_handle IS NOT NULL{scope}
            AND NOT EXISTS (SELECT 1 FROM community_roster WHERE claimed_member_id = f.member_id AND handle = f.followed_handle)
            AND NOT EXISTS (SELECT 1 FROM saved_community_profiles WHERE member_id = f.member_id AND handle = f.followed_handle);
            """);
        if (id is not null)
            clear.Parameters.AddWithValue("$id", id);
        clear.ExecuteNonQuery();
    }

    public ReputationRefreshLease? TryBeginReputationRefresh(string memberId)
    {
        var started = clock.GetUtcNow();
        var now = started.ToUnixTimeSeconds();
        using var connection = Open();
        // Account views during the cooldown need only an indexed read.
        using var due = Command(connection, null, """
            SELECT 1 FROM member_forum_reputation WHERE member_id = $id AND followed_handle IS NOT NULL AND next_attempt_at <= $now;
            """, ("$id", memberId), ("$now", now));
        if (due.ExecuteScalar() is null)
            return null;

        var token = Guid.NewGuid().ToString("N");
        using var acquire = Command(connection, null, """
            UPDATE member_forum_reputation SET lease_token = $token, next_attempt_at = $next
            WHERE member_id = $id AND followed_handle IS NOT NULL AND next_attempt_at <= $now
            RETURNING followed_handle;
            """, ("$id", memberId), ("$token", token), ("$now", now), ("$next", RetryAt(started, RefreshAfterFailure)));
        return acquire.ExecuteScalar() is string handle ? new(memberId, handle, token) : null;
    }

    public void FinishReputationRefresh(ReputationRefreshLease lease, PublicForumReputation? observed)
    {
        var completed = clock.GetUtcNow();
        var now = completed.ToUnixTimeSeconds();
        using var connection = Open();
        const string guard = """
             WHERE member_id = $id AND followed_handle = $handle AND lease_token = $token AND next_attempt_at > $now;
            """;
        if (observed is null || observed.RedStars < 0 || !CommunityReputationReader.CanReadHandle(observed.Handle) ||
            !string.Equals(observed.Handle.Normalize(), lease.Handle, StringComparison.OrdinalIgnoreCase))
        {
            using var failed = Command(connection, null,
                "UPDATE member_forum_reputation SET failed_at = $now, next_attempt_at = $next, lease_token = NULL" + guard,
                ("$id", lease.MemberId), ("$handle", lease.Handle), ("$token", lease.Token),
                ("$now", now), ("$next", RetryAt(completed, RefreshAfterFailure)));
            failed.ExecuteNonQuery();
            return;
        }

        using var success = Command(connection, null, """
            UPDATE member_forum_reputation SET quality_points = $points, red_stars = $stars, captured_at = $now,
                failed_at = NULL, next_attempt_at = $next, lease_token = NULL
            """ + guard, ("$id", lease.MemberId), ("$handle", lease.Handle), ("$token", lease.Token),
            ("$points", observed.QualityPoints), ("$stars", observed.RedStars),
            ("$now", now), ("$next", RetryAt(completed, RefreshAfterSuccess)));
        success.ExecuteNonQuery();
    }

    private static long RetryAt(DateTimeOffset time, int seconds)
    {
        // The database stores whole seconds. Round the deadline up to honour the complete cooldown.
        var instant = time.ToUnixTimeSeconds();
        return instant + seconds + (time > DateTimeOffset.FromUnixTimeSeconds(instant) ? 1 : 0);
    }

    public int AwardReputation(IReadOnlyList<ReputationAward> awards)
    {
        ArgumentNullException.ThrowIfNull(awards);
        if (awards.Count > 20_000)
            throw new ArgumentException("The award batch exceeds 20,000 entries.", nameof(awards));
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        var now = clock.GetUtcNow().ToUnixTimeSeconds();
        var added = 0;
        for (var i = 0; i < awards.Count; i++)
        {
            var award = awards[i];
            var email = NormalizeEmail(award?.Email);
            if (email is null || award is null || !ValidEventId(award.EventId) || award.Points == 0 ||
                string.IsNullOrWhiteSpace(award.Reason) || award.Reason.Length > 240 ||
                award.Reason.EnumerateRunes().Any(r => Rune.GetUnicodeCategory(r) is UnicodeCategory.Control
                    or UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator))
                throw new ArgumentException($"Invalid reputation award at entry {i + 1}.");
            var reason = award.Reason.Trim().Normalize();
            if (reason.Length > 240)
                throw new ArgumentException($"Invalid reputation award at entry {i + 1}.");

            using var target = Command(connection, transaction, "SELECT id FROM members WHERE email = $email;", ("$email", email));
            if (target.ExecuteScalar() is not string id)
                throw new InvalidOperationException($"Reputation entry {i + 1} does not name a verified member.");
            using var previous = Command(connection, transaction,
                "SELECT member_id, points, reason FROM reputation_awards WHERE event_id = $event;", ("$event", award.EventId));
            using (var reader = previous.ExecuteReader())
            {
                if (reader.Read())
                {
                    if (reader.GetString(0) != id || reader.GetInt32(1) != award.Points || reader.GetString(2) != reason)
                        throw new InvalidOperationException($"Reputation entry {i + 1} conflicts with an existing event.");
                    continue;
                }
            }

            using var insert = Command(connection, transaction, """
                INSERT INTO reputation_awards (event_id, member_id, points, reason, awarded_at) VALUES ($event, $id, $points, $reason, $now);
                """, ("$event", award.EventId), ("$id", id), ("$points", award.Points), ("$reason", reason), ("$now", now));
            added += insert.ExecuteNonQuery();
        }
        transaction.Commit();
        return added;
    }

    private static bool ValidEventId(string? value) =>
        value is { Length: > 0 and <= 96 } && char.IsAsciiLetterOrDigit(value[0])
        && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or ':' or '-');
}
