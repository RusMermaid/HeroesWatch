using System.Data.Common;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace HeroesWatch.Web.Accounts;

public sealed record PublicHeroProfile(string Handle, string DisplayName, string? VerifiedForumHandle,
    ForumReputationSnapshot? ForumReading, MemberStatus Status, bool HasFounderBadge)
{
    public int NewsReputation => AccountStore.InitialNewsReputation;
    public string StatusLabel => MemberStatusNames.Label(Status);
}

public sealed partial class AccountStore
{
    private const int MaxCustomPublicHandles = 5;
    private const string PublicProfileColumns = """
        SELECT p.canonical_handle, COALESCE(p.display_name, 'Hero ' || UPPER(SUBSTR(p.fallback_handle, 6))),
            COALESCE(p.member_id = @founder, FALSE), COALESCE(s.status, 'Member'),
            r.handle, f.followed_handle, f.quality_points, f.red_stars, f.captured_at
        FROM member_public_profiles AS p
        LEFT JOIN member_statuses AS s ON s.member_id = p.member_id
        LEFT JOIN member_forum_public_privacy AS privacy ON privacy.member_id = p.member_id
        LEFT JOIN community_roster AS r ON r.claimed_member_id = p.member_id AND privacy.member_id IS NULL
        LEFT JOIN member_forum_reputation AS f ON f.member_id = p.member_id AND r.handle IS NOT NULL
            AND f.authenticated_source = 1
        """;

    private static void MigratePublicProfiles(DbConnection connection, DbTransaction transaction)
    {
        using var schema = Command(connection, transaction, """
            CREATE TABLE member_public_profiles (
                member_id TEXT PRIMARY KEY NOT NULL REFERENCES members(id) ON DELETE CASCADE,
                fallback_handle TEXT NOT NULL,
                canonical_handle TEXT NOT NULL,
                display_name TEXT
            );
            CREATE TABLE member_public_handles (
                handle_key TEXT PRIMARY KEY NOT NULL,
                handle TEXT NOT NULL,
                member_id TEXT REFERENCES members(id) ON DELETE SET NULL
            );
            CREATE INDEX public_handles_by_member ON member_public_handles(member_id);
            """);
        schema.ExecuteNonQuery();

        using var version = Command(connection, transaction, "PRAGMA user_version = 3;");
        version.ExecuteNonQuery();
    }

    private void RepairMissingPublicProfiles(DbConnection connection, DbTransaction transaction)
    {
        // Each physical member can own at most one public profile, so matching counts require no backfill.
        using var needsBackfill = Command(connection, transaction, """
            SELECT (SELECT COUNT(*) FROM member_public_profiles) <> (SELECT COUNT(*) FROM members);
            """);
        if (Convert.ToInt64(needsBackfill.ExecuteScalar(), CultureInfo.InvariantCulture) == 0)
            return;

        // An older version can create members during a rollback. Keep all existing public handles.
        // Only the configured founder's existing nickname is public on upgrade.
        using var members = Command(connection, transaction, """
            SELECT m.id, n.nickname FROM members AS m
            LEFT JOIN member_nicknames AS n ON n.member_id = m.id AND n.member_id = @founder
            WHERE NOT EXISTS (SELECT 1 FROM member_public_profiles WHERE member_id = m.id);
            """, ("@founder", founderMemberId));
        var existing = new List<(string Id, string? Nickname)>();
        using (var reader = members.ExecuteReader())
        {
            while (reader.Read())
                existing.Add((reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1)));
        }
        foreach (var member in existing)
            CreatePublicProfile(connection, transaction, member.Id, member.Nickname);
    }

    public PublicHeroProfile? GetPublicProfileByHandle(string handle) => PublicHandleKey(handle) is { } key
        ? ReadPublicProfile(key, byMember: false) : null;

    public PublicHeroProfile? GetPublicProfileForMember(string memberId) => ReadPublicProfile(memberId, byMember: true);

    private PublicHeroProfile? ReadPublicProfile(string key, bool byMember)
    {
        var lookup = byMember ? " WHERE p.member_id = @key;" :
            " JOIN member_public_handles AS h ON h.member_id = p.member_id WHERE h.handle_key = @key;";
        using var connection = Open();
        using var query = Command(connection, null, PublicProfileColumns + lookup,
            ("@key", key), ("@founder", founderMemberId));
        using var reader = query.ExecuteReader();
        if (!reader.Read())
            return null;

        var hasFounderBadge = reader.GetBoolean(2);
        var status = MemberStatusNames.Parse(reader.GetString(3));
        var verifiedHandle = reader.IsDBNull(4) ? null : reader.GetString(4);
        if (!CanImportForumReputation(verifiedHandle))
            verifiedHandle = null;

        // Match using the same NFC/ordinal rules on both database engines before projecting a reading.
        var followedHandle = reader.IsDBNull(5) ? null : reader.GetString(5);
        var forumReading = verifiedHandle is not null && CompareForumHandles(verifiedHandle, followedHandle) == 0
            ? ReadForumSnapshot(reader, 6, verifiedHandle, authenticated: true) : null;
        return new PublicHeroProfile(reader.GetString(0), reader.GetString(1), verifiedHandle, forumReading,
            status, hasFounderBadge);
    }

    private static void CreatePublicProfile(DbConnection connection, DbTransaction transaction,
        string memberId, string? nickname)
    {
        string fallback;
        do
        {
            fallback = "hero-" + RandomNumberGenerator.GetHexString(16, lowercase: true);
        }
        while (ReservePublicHandle(connection, transaction, memberId, fallback, fallback.ToUpperInvariant()) is null);

        using var profile = Command(connection, transaction, """
            INSERT INTO member_public_profiles (member_id, fallback_handle, canonical_handle)
            VALUES (@id, @fallback, @fallback);
            """, ("@id", memberId), ("@fallback", fallback));
        profile.ExecuteNonQuery();
        if (nickname is not null)
            PublishNickname(connection, transaction, memberId, nickname);
    }

    private static void PublishNickname(DbConnection connection, DbTransaction transaction,
        string memberId, string nickname)
    {
        var name = LocalNickname.FromForumHandle(nickname);
        if (name is not null && IsReservedPublicNickname(connection, transaction, memberId, name.Key))
            return;

        var atLimit = name is not null && CustomPublicHandleLimitReached(connection, transaction, memberId);
        var vanity = name is null ? null : string.Join('-', name.Display.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        string? canonical = null;
        if (PublicHandleKey(vanity) is { } key && !IsGeneratedHandle(key))
            canonical = atLimit ? FindOwnedPublicHandle(connection, transaction, memberId, key)
                : ReservePublicHandle(connection, transaction, memberId, vanity!, key);

        using var profile = Command(connection, transaction, """
            UPDATE member_public_profiles SET
                canonical_handle = COALESCE(@handle, CASE WHEN @keepAddress THEN canonical_handle ELSE fallback_handle END),
                display_name = @name
            WHERE member_id = @id;
            """, ("@id", memberId), ("@handle", canonical), ("@name", name?.Display), ("@keepAddress", atLimit));
        profile.ExecuteNonQuery();
    }

    private static bool IsReservedPublicNickname(DbConnection connection, DbTransaction? transaction,
        string memberId, string nicknameKey)
    {
        // Spaces become hyphens in vanity URLs. Use the normalized key so compatibility
        // spellings cannot display a nickname that matches another member's reserved address.
        using var reserved = Command(connection, transaction, """
            SELECT 1 FROM member_public_handles
            WHERE handle_key = @key AND (member_id IS NULL OR member_id <> @id);
            """, ("@id", memberId), ("@key", nicknameKey.Replace(' ', '-')));
        return reserved.ExecuteScalar() is not null;
    }

    private static bool CustomPublicHandleLimitReached(DbConnection connection, DbTransaction transaction, string memberId)
    {
        using var total = Command(connection, transaction, """
            SELECT COUNT(*)
            FROM member_public_handles AS h
            JOIN member_public_profiles AS p ON p.member_id = h.member_id
            WHERE h.member_id = @id AND h.handle <> p.fallback_handle;
            """, ("@id", memberId));
        return Convert.ToInt64(total.ExecuteScalar(), CultureInfo.InvariantCulture) >= MaxCustomPublicHandles;
    }

    private static string? ReservePublicHandle(DbConnection connection, DbTransaction transaction,
        string memberId, string handle, string key)
    {
        using var reserve = Command(connection, transaction, """
            INSERT INTO member_public_handles (handle_key, handle, member_id) VALUES (@key, @handle, @id)
            ON CONFLICT(handle_key) DO NOTHING;
            """, ("@key", key), ("@handle", handle), ("@id", memberId));
        if (reserve.ExecuteNonQuery() != 0)
            return handle;

        return FindOwnedPublicHandle(connection, transaction, memberId, key);
    }

    private static string? FindOwnedPublicHandle(DbConnection connection, DbTransaction transaction,
        string memberId, string key)
    {
        // Reusing a previous nickname retains its original URL spelling.
        using var existing = Command(connection, transaction, """
            SELECT handle FROM member_public_handles WHERE handle_key = @key AND member_id = @id;
            """, ("@key", key), ("@id", memberId));
        return existing.ExecuteScalar() as string;
    }

    private static bool IsGeneratedHandle(string key) => key.Length == 21 &&
        key.StartsWith("HERO-", StringComparison.Ordinal) && key[5..].All(char.IsAsciiHexDigit);

    public static string? PublicHandleKey(string? handle)
    {
        if (handle is not { Length: > 0 and <= 256 } || !handle.EnumerateRunes().All(IsPublicHandleRune))
            return null;

        var name = LocalNickname.Parse(handle);
        return name is not null && name.Key.EnumerateRunes().All(IsPublicHandleRune) ? name.Key : null;
    }

    private static bool IsPublicHandleRune(Rune rune) => rune.Value is '-' or '_' || Rune.IsLetterOrDigit(rune) ||
        Rune.GetUnicodeCategory(rune) is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark
            or UnicodeCategory.EnclosingMark;
}
