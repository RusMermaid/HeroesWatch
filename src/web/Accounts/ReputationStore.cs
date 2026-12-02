using System.Globalization;
using System.Text;
using Microsoft.Data.Sqlite;

namespace HeroesWatch.Web.Accounts;

public sealed record ForumReputationSnapshot(string Handle, int QualityPoints, int RedStars, DateTimeOffset CapturedAt)
{
    public static string ProfileUrl(string handle) =>
        $"http://heroescommunity.com/member.php3?action=viewprofile&UserName={Uri.EscapeDataString(handle)}";
}

public sealed record MemberReputation(long LocalPoints, string? FollowedHandle, ForumReputationSnapshot? Forum,
    DateTimeOffset? LastFailureAt, DateTimeOffset? NextRefreshAt, bool HasFounderBadge = false,
    bool HasFollowDecision = false, MemberStatus Status = MemberStatus.Member)
{
    public int NewsReputation => AccountStore.InitialNewsReputation;
    public string StatusLabel => MemberStatusNames.Label(Status);
}

public sealed record ReputationRefreshLease(string MemberId, string Handle, string Token);
public sealed record ReputationAward(string EventId, string Email, int Points, string Reason);

public sealed partial class AccountStore
{
    // News participation has no earning rules yet. The legacy award ledger remains independent.
    internal const int InitialNewsReputation = 0;
    private const int RefreshAfterSuccess = 24 * 60 * 60;
    private const int RefreshAfterFailure = 60 * 60;
    private const string ClearForumSnapshot = """
        quality_points = NULL, red_stars = NULL, captured_at = NULL, failed_at = NULL, lease_token = NULL
        """;
    private const string ClearForumData = "followed_handle = NULL, " + ClearForumSnapshot;
    private const string SelectedForumHandle = """
        COALESCE(
            (SELECT handle FROM saved_community_profiles WHERE member_id = $id AND handle = $handle COLLATE hw_forum_handle),
            (SELECT handle FROM community_roster WHERE claimed_member_id = $id AND handle = $handle COLLATE hw_forum_handle)
        )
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
                   f.followed_handle, f.quality_points, f.red_stars, f.captured_at, f.failed_at, f.next_attempt_at,
                   f.member_id IS NOT NULL, COALESCE(s.status, 'Member')
            FROM members AS m
            LEFT JOIN member_forum_reputation AS f ON f.member_id = m.id
            LEFT JOIN member_statuses AS s ON s.member_id = m.id
            WHERE m.id = $id;
            """, ("$id", memberId));
        using var reader = query.ExecuteReader();
        if (!reader.Read())
            throw new InvalidOperationException("The member account could not be found.");

        var local = reader.GetInt64(0);
        var hasFounderBadge = string.Equals(memberId, founderMemberId, StringComparison.Ordinal);
        var status = MemberStatusNames.Parse(reader.GetString(8));
        if (reader.IsDBNull(1))
            return new(local, null, null, null, null, hasFounderBadge, reader.GetBoolean(7), status);
        var handle = reader.GetString(1);
        var snapshot = ReadForumSnapshot(reader, 2, handle);
        var next = reader.GetInt64(6);
        return new(local, handle, snapshot,
            reader.IsDBNull(5) ? null : DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(5)),
            next == 0 ? null : DateTimeOffset.FromUnixTimeSeconds(next), hasFounderBadge, HasFollowDecision: true,
            Status: status);
    }

    private static ForumReputationSnapshot? ReadForumSnapshot(SqliteDataReader reader, int firstColumn, string handle)
    {
        if (reader.IsDBNull(firstColumn) || reader.IsDBNull(firstColumn + 1) || reader.IsDBNull(firstColumn + 2))
            return null;

        return new ForumReputationSnapshot(handle, reader.GetInt32(firstColumn), reader.GetInt32(firstColumn + 1),
            DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(firstColumn + 2)));
    }

    internal static int CompareForumHandles(string? first, string? second) =>
        string.Compare(first?.Normalize(), second?.Normalize(), StringComparison.OrdinalIgnoreCase);

    private static string? FindForumHandleSpelling(SqliteConnection connection, SqliteTransaction transaction,
        string memberId, string handle)
    {
        using var query = Command(connection, transaction, $"SELECT {SelectedForumHandle};",
            ("$id", memberId), ("$handle", handle));
        return query.ExecuteScalar() as string;
    }

    internal static bool CanImportForumReputation(string? handle) =>
        CommunityReputationReader.CanReadHandle(handle) && !handle!.Normalize(NormalizationForm.FormKC).Contains('@');

    public bool TryStartAutomaticReputationFollow(string memberId, string handle)
    {
        if (!CanImportForumReputation(handle))
            return false;
        using var connection = Open();
        return RecordInitialFollow(connection, null, memberId, handle);
    }

    // Once any choice exists, including a pause, only an explicit follow can replace it.
    private static bool RecordInitialFollow(SqliteConnection connection, SqliteTransaction? transaction,
        string memberId, string handle)
    {
        using var start = Command(connection, transaction, $"""
            INSERT INTO member_forum_reputation (member_id, followed_handle)
            SELECT $id, selected.handle FROM (SELECT {SelectedForumHandle} AS handle) AS selected
            WHERE selected.handle IS NOT NULL
            ON CONFLICT(member_id) DO NOTHING;
            """, ("$id", memberId), ("$handle", handle));
        return start.ExecuteNonQuery() != 0;
    }

    public bool SetReputationFollow(string memberId, string? handle)
    {
        if (handle is not null && !CanImportForumReputation(handle))
            return false;
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        using var eligible = Command(connection, transaction, $"""
            SELECT {SelectedForumHandle} FROM members WHERE id = $id;
            """, ("$id", memberId), ("$handle", handle));
        string? selected;
        using (var reader = eligible.ExecuteReader())
        {
            if (!reader.Read())
                return false;
            selected = reader.IsDBNull(0) ? null : reader.GetString(0);
        }
        if (handle is not null && selected is null)
            return false;
        SetFollow(connection, transaction, memberId, selected);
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
            WHERE m.id = $id AND NOT EXISTS (
                SELECT 1 FROM member_forum_reputation WHERE member_id = m.id
            );
            """, ("$id", memberId));
        string? bookmark;
        using (var reader = source.ExecuteReader())
        {
            if (!reader.Read() || !reader.IsDBNull(0))
                return true;
            bookmark = reader.IsDBNull(1) ? null : reader.GetString(1);
        }
        var handle = bookmark ?? nickname;
        if (!CanImportForumReputation(handle))
            return true;
        if (CompareForumHandles(handle, expectedHandle ?? nickname) != 0)
            return false;

        if (bookmark is null)
            WriteSavedProfile(connection, transaction, memberId, handle);
        RecordInitialFollow(connection, transaction, memberId, handle);
        return true;
    }

    private static void SetFollow(SqliteConnection connection, SqliteTransaction transaction, string id, string? handle)
    {
        // Keep the per-member retry deadline through switches and withdrawal. Old leases and snapshots are discarded.
        using var follow = Command(connection, transaction, $"""
            INSERT INTO member_forum_reputation (member_id, followed_handle) VALUES ($id, $handle)
            ON CONFLICT(member_id) DO UPDATE SET followed_handle = excluded.followed_handle, {ClearForumSnapshot}
            WHERE member_forum_reputation.followed_handle IS NOT excluded.followed_handle COLLATE hw_forum_handle;
            """, ("$id", id), ("$handle", handle));
        follow.ExecuteNonQuery();
    }

    private static void ReplaceFollowedShortcut(SqliteConnection connection, SqliteTransaction transaction,
        string memberId, string replacement)
    {
        using var replace = Command(connection, transaction, $"""
            UPDATE member_forum_reputation AS f SET followed_handle = $handle, {ClearForumSnapshot}
            WHERE f.member_id = $id AND f.followed_handle IS NOT NULL AND f.followed_handle <> $handle COLLATE hw_forum_handle
            AND EXISTS (SELECT 1 FROM saved_community_profiles
                WHERE member_id = f.member_id AND handle = f.followed_handle COLLATE hw_forum_handle)
            AND NOT EXISTS (SELECT 1 FROM community_roster
                WHERE claimed_member_id = f.member_id AND handle = f.followed_handle COLLATE hw_forum_handle);
            """, ("$id", memberId), ("$handle", replacement));
        replace.ExecuteNonQuery();
    }

    private static void WithdrawIneligibleFollows(SqliteConnection connection, SqliteTransaction transaction, string? id)
    {
        var scope = id is null ? "" : " AND f.member_id = $id";
        using var clear = Command(connection, transaction, $"""
            UPDATE member_forum_reputation AS f SET {ClearForumData} WHERE f.followed_handle IS NOT NULL{scope}
            AND NOT EXISTS (SELECT 1 FROM community_roster
                WHERE claimed_member_id = f.member_id AND handle = f.followed_handle COLLATE hw_forum_handle)
            AND NOT EXISTS (SELECT 1 FROM saved_community_profiles
                WHERE member_id = f.member_id AND handle = f.followed_handle COLLATE hw_forum_handle);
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
            CompareForumHandles(observed.Handle, lease.Handle) != 0)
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
