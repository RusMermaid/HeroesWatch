using System.Data.Common;
using System.Globalization;
using System.Text;

namespace HeroesWatch.Web.Accounts;

public sealed record ForumReputationSnapshot(string Handle, int QualityPoints, int RedStars, DateTimeOffset CapturedAt,
    bool IsAuthenticated = false)
{
    public static string ProfileUrl(string handle) => CommunityReputationReader.ProfileUri(handle).AbsoluteUri;
}

public sealed record MemberReputation(long LocalPoints, string? FollowedHandle, ForumReputationSnapshot? Forum,
    DateTimeOffset? LastFailureAt, DateTimeOffset? NextRefreshAt, bool HasFounderBadge = false,
    bool HasFollowDecision = false, MemberStatus Status = MemberStatus.Member, bool PublicForumReputationHidden = false,
    bool UpdatesPaused = false)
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
        quality_points = NULL, red_stars = NULL, captured_at = NULL, authenticated_source = 0,
        failed_at = NULL, lease_token = NULL, updates_paused = 0
        """;
    private static void InitializeReputation(DbConnection connection, DbTransaction transaction)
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
    }

    private static void RepairReputationFollows(DbConnection connection, DbTransaction transaction)
    {
        // A previous application version may have edited a bookmark during a rollback.
        using var clear = Command(connection, transaction, $"""
            UPDATE member_forum_reputation AS f SET followed_handle = NULL, {ClearForumSnapshot}
            WHERE f.followed_handle IS NOT NULL
            AND NOT EXISTS (SELECT 1 FROM community_roster WHERE claimed_member_id = f.member_id
                            AND handle = f.followed_handle COLLATE hw_forum_handle)
            AND NOT EXISTS (SELECT 1 FROM saved_community_profiles WHERE member_id = f.member_id
                            AND handle = f.followed_handle COLLATE hw_forum_handle);
            """);
        clear.ExecuteNonQuery();
    }

    public MemberReputation GetReputation(string memberId)
    {
        using var connection = Open();
        using var query = Command(connection, null, """
            SELECT (SELECT COALESCE(SUM(points), 0) FROM reputation_awards WHERE member_id = m.id),
                   f.followed_handle, f.quality_points, f.red_stars, f.captured_at, f.failed_at, f.next_attempt_at,
                   f.member_id IS NOT NULL, COALESCE(s.status, 'Member'),
                   COALESCE(f.authenticated_source = 1, FALSE), p.member_id IS NOT NULL, f.updates_paused
            FROM members AS m
            LEFT JOIN member_forum_reputation AS f ON f.member_id = m.id
            LEFT JOIN member_statuses AS s ON s.member_id = m.id
            LEFT JOIN member_forum_public_privacy AS p ON p.member_id = m.id
            WHERE m.id = @id;
            """, ("@id", memberId));
        using var reader = query.ExecuteReader();
        if (!reader.Read())
            throw new InvalidOperationException("The member account could not be found.");

        var local = reader.GetInt64(0);
        var hasFounderBadge = string.Equals(memberId, founderMemberId, StringComparison.Ordinal);
        var status = MemberStatusNames.Parse(reader.GetString(8));
        var hidden = reader.GetBoolean(10);
        if (reader.IsDBNull(1))
            return new(local, null, null, null, null, hasFounderBadge, reader.GetBoolean(7), status, hidden);
        var handle = reader.GetString(1);
        var snapshot = ReadForumSnapshot(reader, 2, handle, reader.GetBoolean(9));
        var next = reader.GetInt64(6);
        var paused = reader.GetInt32(11) == 1;
        return new(local, handle, snapshot,
            reader.IsDBNull(5) ? null : DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(5)),
            paused || next == 0 ? null : DateTimeOffset.FromUnixTimeSeconds(next), hasFounderBadge,
            HasFollowDecision: true, Status: status, PublicForumReputationHidden: hidden, UpdatesPaused: paused);
    }

    public bool SetReputationUpdatesPaused(string memberId, bool paused, string expectedHandle)
    {
        if (!CanImportForumReputation(expectedHandle))
            return false;

        using var connection = Open();
        using var transaction = BeginWrite(connection);
        var sources = ReadForumSources(connection, transaction, memberId);
        if (sources?.Followed is not { } handle || CompareForumHandles(handle, expectedHandle) != 0 ||
            sources.Match(handle) is null)
            return false;

        // A pause invalidates any in-flight result. Keep the original deadline, even for an
        // interrupted lease. Replaying a resume must leave a newly acquired lease alone.
        if (sources.UpdatesPaused != paused)
        {
            using var update = Command(connection, transaction, """
                UPDATE member_forum_reputation SET updates_paused = @paused, lease_token = NULL
                WHERE member_id = @id AND followed_handle = @handle;
                """, ("@paused", paused ? 1 : 0), ("@id", memberId), ("@handle", handle));
            if (update.ExecuteNonQuery() != 1)
                return false;
        }
        transaction.Commit();
        return true;
    }

    public bool SetPublicForumReputationVisibility(string memberId, bool visible)
    {
        using var connection = Open();
        using var transaction = BeginWrite(connection);
        using var member = Command(connection, transaction, "SELECT 1 FROM members WHERE id = @id;", ("@id", memberId));
        if (member.ExecuteScalar() is null)
            return false;

        using var visibility = Command(connection, transaction, visible
            ? "DELETE FROM member_forum_public_privacy WHERE member_id = @id;"
            : """
                INSERT INTO member_forum_public_privacy (member_id) VALUES (@id)
                ON CONFLICT(member_id) DO NOTHING;
                """, ("@id", memberId));
        visibility.ExecuteNonQuery();
        transaction.Commit();
        return true;
    }

    private static ForumReputationSnapshot? ReadForumSnapshot(DbDataReader reader, int firstColumn, string handle,
        bool authenticated)
    {
        if (reader.IsDBNull(firstColumn) || reader.IsDBNull(firstColumn + 1) || reader.IsDBNull(firstColumn + 2))
            return null;

        return new ForumReputationSnapshot(handle, reader.GetInt32(firstColumn), reader.GetInt32(firstColumn + 1),
            DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(firstColumn + 2)), authenticated);
    }

    internal static int CompareForumHandles(string? first, string? second) =>
        string.Compare(first?.Normalize(), second?.Normalize(), StringComparison.OrdinalIgnoreCase);

    private sealed record ForumSources(string? Saved, string? Verified, string? Followed, bool HasDecision,
        bool UpdatesPaused)
    {
        public string? Match(string handle)
        {
            if (CompareForumHandles(handle, Saved) == 0)
                return Saved;
            return CompareForumHandles(handle, Verified) == 0 ? Verified : null;
        }
    }

    private static ForumSources? ReadForumSources(DbConnection connection, DbTransaction transaction, string memberId)
    {
        using var query = Command(connection, transaction, """
            SELECT s.handle, r.handle, f.followed_handle, f.member_id IS NOT NULL, COALESCE(f.updates_paused, 0)
            FROM members m
            LEFT JOIN saved_community_profiles s ON s.member_id = m.id
            LEFT JOIN community_roster r ON r.claimed_member_id = m.id
            LEFT JOIN member_forum_reputation f ON f.member_id = m.id
            WHERE m.id = @id;
            """, ("@id", memberId));
        using var row = query.ExecuteReader();
        return row.Read() ? new ForumSources(row.IsDBNull(0) ? null : row.GetString(0),
            row.IsDBNull(1) ? null : row.GetString(1), row.IsDBNull(2) ? null : row.GetString(2),
            row.GetBoolean(3), row.GetInt32(4) == 1) : null;
    }

    internal static bool CanImportForumReputation(string? handle) =>
        CommunityReputationReader.CanReadHandle(handle) && !handle!.Normalize(NormalizationForm.FormKC).Contains('@');

    private static void StartVerifiedReputationFollow(DbConnection connection, DbTransaction transaction,
        string memberId, string handle)
    {
        if (!CanImportForumReputation(handle))
            return;

        // Only a claimed invitation or a roster opt-in can initialize a verified follow.
        // An existing follow or explicit disconnect takes priority.
        using var follow = Command(connection, transaction, """
            INSERT INTO member_forum_reputation (member_id, followed_handle) VALUES (@id, @handle)
            ON CONFLICT(member_id) DO NOTHING;
            """, ("@id", memberId), ("@handle", handle));
        follow.ExecuteNonQuery();
    }

    internal IReadOnlyList<(string MemberId, string Handle)> GetDueVerifiedReputationFollows(int limit)
    {
        using var connection = Open();
        using var query = Command(connection, null, """
            SELECT r.claimed_member_id, COALESCE(f.followed_handle, r.handle), r.handle
            FROM community_roster AS r
            LEFT JOIN member_forum_reputation AS f ON f.member_id = r.claimed_member_id
            WHERE r.claimed_member_id IS NOT NULL AND
                (f.member_id IS NULL OR
                 (f.followed_handle IS NOT NULL AND f.updates_paused = 0 AND f.next_attempt_at <= @now))
            ORDER BY COALESCE(f.next_attempt_at, 0), r.claimed_member_id;
            """, ("@now", clock.GetUtcNow().ToUnixTimeSeconds()));
        using var reader = query.ExecuteReader();
        var due = new List<(string MemberId, string Handle)>(limit);
        while (due.Count < limit && reader.Read())
        {
            var handle = reader.GetString(1);
            if (CanImportForumReputation(handle) && CompareForumHandles(handle, reader.GetString(2)) == 0)
                due.Add((reader.GetString(0), handle));
        }
        return due;
    }

    public bool SetReputationFollow(string memberId, string? handle)
    {
        if (handle is not null && !CanImportForumReputation(handle))
            return false;
        using var connection = Open();
        using var transaction = BeginWrite(connection);
        var sources = ReadForumSources(connection, transaction, memberId);
        if (sources is null)
            return false;
        var selected = handle is null ? null : sources.Match(handle);
        if (handle is not null && selected is null)
            return false;
        SetFollow(connection, transaction, memberId, selected, sources);
        transaction.Commit();
        return true;
    }

    private static void DeclineNicknameFollow(DbConnection connection, DbTransaction transaction, string memberId)
    {
        // A nickname form can predate an explicit choice made in another tab.
        if (ReadForumSources(connection, transaction, memberId) is { HasDecision: false, Verified: null } sources)
            SetFollow(connection, transaction, memberId, null, sources);
    }

    private static bool FollowFromOnboarding(DbConnection connection, DbTransaction transaction,
        string memberId, string nickname, string? expectedHandle)
    {
        var sources = ReadForumSources(connection, transaction, memberId);
        if (sources is not { Verified: null, HasDecision: false })
            return true;
        var bookmark = sources.Saved;
        var handle = bookmark ?? nickname;
        if (!CanImportForumReputation(handle))
            return true;
        if (CompareForumHandles(handle, expectedHandle ?? nickname) != 0)
            return false;

        if (bookmark is null)
            WriteSavedProfile(connection, transaction, memberId, handle);
        SetFollow(connection, transaction, memberId, handle, sources);
        return true;
    }

    private static void SetFollow(DbConnection connection, DbTransaction transaction, string id, string? handle,
        ForumSources? sources = null)
    {
        sources ??= ReadForumSources(connection, transaction, id);
        if (sources is { HasDecision: true } && CompareForumHandles(sources.Followed, handle) == 0)
            return;

        // Keep the per-member retry deadline through switches and withdrawal. Old leases and snapshots are discarded.
        using var follow = Command(connection, transaction, $"""
            INSERT INTO member_forum_reputation (member_id, followed_handle) VALUES (@id, @handle)
            ON CONFLICT(member_id) DO UPDATE SET followed_handle = excluded.followed_handle, {ClearForumSnapshot};
            """, ("@id", id), ("@handle", handle));
        follow.ExecuteNonQuery();
    }

    public ReputationRefreshLease? TryBeginReputationRefresh(string memberId) =>
        TryBeginReputationRefresh(memberId, expectedHandle: null, verifiedOnly: false);

    internal ReputationRefreshLease? TryBeginReputationRefresh(string memberId, string? expectedHandle, bool verifiedOnly)
    {
        var started = clock.GetUtcNow();
        var now = started.ToUnixTimeSeconds();
        using var connection = Open();
        // A request that lost its due slot needs only an indexed read.
        using var due = Command(connection, null, """
            SELECT 1 FROM members AS m
            LEFT JOIN member_forum_reputation AS f ON f.member_id = m.id
            WHERE m.id = @id AND
                ((@verified AND f.member_id IS NULL) OR
                 (f.followed_handle IS NOT NULL AND f.updates_paused = 0 AND f.next_attempt_at <= @now));
            """, ("@id", memberId), ("@now", now), ("@verified", verifiedOnly));
        if (due.ExecuteScalar() is null)
            return null;

        var token = Guid.NewGuid().ToString("N");
        using var transaction = BeginWrite(connection);
        var sources = ReadForumSources(connection, transaction, memberId);
        // Older builds could claim a roster link before creating a follow decision.
        if (verifiedOnly && sources is { HasDecision: false, Verified: { } verified } &&
            CanImportForumReputation(verified) && CompareForumHandles(expectedHandle, verified) == 0)
        {
            StartVerifiedReputationFollow(connection, transaction, memberId, verified);
            sources = sources with { Followed = verified };
        }
        if (sources?.Followed is not { } followed || !CanImportForumReputation(followed) ||
            (expectedHandle is not null && CompareForumHandles(expectedHandle, followed) != 0) ||
            (verifiedOnly ? CompareForumHandles(sources.Verified, followed) != 0 : sources.Match(followed) is null))
            return null;

        using var acquire = Command(connection, transaction, """
            UPDATE member_forum_reputation SET lease_token = @token, next_attempt_at = @next
            WHERE member_id = @id AND followed_handle IS NOT NULL AND updates_paused = 0 AND next_attempt_at <= @now
            RETURNING followed_handle;
            """, ("@id", memberId), ("@token", token), ("@now", now), ("@next", RetryAt(started, RefreshAfterFailure)));
        var selected = acquire.ExecuteScalar() as string;
        transaction.Commit();
        return selected is null ? null : new(memberId, selected, token);
    }

    public void FinishReputationRefresh(ReputationRefreshLease lease, PublicForumReputation? observed)
    {
        var completed = clock.GetUtcNow();
        var now = completed.ToUnixTimeSeconds();
        using var connection = Open();
        using var transaction = BeginWrite(connection);
        const string guard = """
             WHERE member_id = @id AND followed_handle = @handle AND updates_paused = 0
               AND lease_token = @token AND next_attempt_at > @now;
            """;
        if (observed is not { IsAuthenticated: true } || observed.RedStars < 0 || !CanImportForumReputation(observed.Handle) ||
            CompareForumHandles(observed.Handle, lease.Handle) != 0)
        {
            using var failed = Command(connection, transaction,
                "UPDATE member_forum_reputation SET failed_at = @now, next_attempt_at = @next, lease_token = NULL" + guard,
                ("@id", lease.MemberId), ("@handle", lease.Handle), ("@token", lease.Token),
                ("@now", now), ("@next", RetryAt(completed, RefreshAfterFailure)));
            failed.ExecuteNonQuery();
            transaction.Commit();
            return;
        }

        using var success = Command(connection, transaction, """
            UPDATE member_forum_reputation SET quality_points = @points, red_stars = @stars, captured_at = @now,
                authenticated_source = 1, failed_at = NULL, next_attempt_at = @next, lease_token = NULL
            """ + guard, ("@id", lease.MemberId), ("@handle", lease.Handle), ("@token", lease.Token),
            ("@points", observed.QualityPoints), ("@stars", observed.RedStars),
            ("@now", now), ("@next", RetryAt(completed, RefreshAfterSuccess)));
        success.ExecuteNonQuery();
        transaction.Commit();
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
        using var transaction = BeginWrite(connection);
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

            using var target = Command(connection, transaction, "SELECT id FROM members WHERE email = @email;", ("@email", email));
            if (target.ExecuteScalar() is not string id)
                throw new InvalidOperationException($"Reputation entry {i + 1} does not name a verified member.");
            using var previous = Command(connection, transaction,
                "SELECT member_id, points, reason FROM reputation_awards WHERE event_id = @event;", ("@event", award.EventId));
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
                INSERT INTO reputation_awards (event_id, member_id, points, reason, awarded_at) VALUES (@event, @id, @points, @reason, @now);
                """, ("@event", award.EventId), ("@id", id), ("@points", award.Points), ("@reason", reason), ("@now", now));
            added += insert.ExecuteNonQuery();
        }
        transaction.Commit();
        return added;
    }

    private static bool ValidEventId(string? value) =>
        value is { Length: > 0 and <= 96 } && char.IsAsciiLetterOrDigit(value[0])
        && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or ':' or '-');
}
