using System.Data.Common;
using System.Security.Cryptography;
using Microsoft.AspNetCore.WebUtilities;

namespace HeroesWatch.Web.Accounts;

internal sealed record RegisteredMemberSession(string Token, DateTimeOffset IssuedAt,
    DateTimeOffset ExpiresAt, DateTimeOffset AbsoluteExpiresAt)
{
    public override string ToString() => nameof(RegisteredMemberSession);
}

public sealed partial class AccountStore
{
    internal static readonly TimeSpan SessionIdleLifetime = TimeSpan.FromDays(1);
    internal static readonly TimeSpan SessionAbsoluteLifetime = TimeSpan.FromDays(7);

    // Each state change checks the member and both clocks while holding the database row.
    private const string ActiveSession = """
        member_id = @member AND session_hash = @hash AND revoked_at IS NULL
        AND issued_at <= @now AND last_seen_at > @idle_cutoff AND absolute_expires_at > @now
        """;

    internal RegisteredMemberSession CreateMemberSession(string memberId)
    {
        var issued = clock.GetUtcNow().ToUnixTimeSeconds();
        var absolute = issued + (long)SessionAbsoluteLifetime.TotalSeconds;
        var bytes = RandomNumberGenerator.GetBytes(32);
        using var connection = Open();
        using var transaction = BeginWrite(connection);
        // A retired row must outlive any previous-format cookie which might have named that session.
        using var cleanup = Command(connection, transaction,
            "DELETE FROM member_sessions WHERE absolute_expires_at <= @now;", ("@now", issued));
        cleanup.ExecuteNonQuery();
        using var insert = Command(connection, transaction, """
            INSERT INTO member_sessions (session_hash, member_id, issued_at, last_seen_at, absolute_expires_at)
            SELECT @hash, id, @now, @now, @absolute FROM members WHERE id = @member;
            """, ("@hash", SHA256.HashData(bytes)), ("@member", memberId), ("@now", issued), ("@absolute", absolute));
        if (insert.ExecuteNonQuery() != 1)
            throw new InvalidOperationException("The member session could not be issued.");
        transaction.Commit();
        var start = DateTimeOffset.FromUnixTimeSeconds(issued);
        return new(WebEncoders.Base64UrlEncode(bytes), start, start + SessionIdleLifetime,
            DateTimeOffset.FromUnixTimeSeconds(absolute));
    }

    internal DateTimeOffset? ValidateMemberSession(string memberId, string sessionId,
        DateTimeOffset? legacyIssuedAt = null)
    {
        if (HashSessionSecret(sessionId) is not { } hash)
            return null;
        using var connection = Open();
        var now = clock.GetUtcNow().ToUnixTimeSeconds();
        var idleSeconds = (long)SessionIdleLifetime.TotalSeconds;
        using var transaction = legacyIssuedAt.HasValue ? BeginWrite(connection) : null;
        if (legacyIssuedAt is { } legacy)
        {
            var issued = legacy.ToUnixTimeSeconds();
            if (issued > now || issued <= now - idleSeconds)
                return null;
            // Only an authenticated, unexpired cookie without the new registry marker reaches this
            // path. Use its signed issuance as the oldest known start. Never replace an existing row,
            // including its revocation tombstone. All old-format tickets expire within one idle day.
            using var adopt = Command(connection, transaction, """
                INSERT INTO member_sessions (session_hash, member_id, issued_at, last_seen_at, absolute_expires_at)
                SELECT @hash, id, @issued, @now, @absolute FROM members WHERE id = @member
                ON CONFLICT (session_hash) DO NOTHING;
                """, ("@hash", hash), ("@member", memberId), ("@issued", issued), ("@now", now),
                ("@absolute", issued + (long)SessionAbsoluteLifetime.TotalSeconds));
            adopt.ExecuteNonQuery();
        }

        // An ordinary request takes one indexed atomic update, not the account-wide write gate.
        // A concurrent revocation can never be undone by this touch.
        using var touch = Command(connection, transaction, $"""
            UPDATE member_sessions SET last_seen_at = CASE WHEN last_seen_at < @now THEN @now ELSE last_seen_at END
            WHERE {ActiveSession} RETURNING absolute_expires_at;
            """, ("@member", memberId), ("@hash", hash), ("@now", now), ("@idle_cutoff", now - idleSeconds));
        var deadline = touch.ExecuteScalar();
        transaction?.Commit();
        return deadline is long absolute ? DateTimeOffset.FromUnixTimeSeconds(Math.Min(absolute, now + idleSeconds)) : null;
    }

    internal void RevokeMemberSession(string memberId, string sessionId)
    {
        if (HashSessionSecret(sessionId) is not { } hash)
            return;
        using var connection = Open();
        using var transaction = BeginWrite(connection);
        var now = clock.GetUtcNow().ToUnixTimeSeconds();
        // Preserve a tombstone even if a still-valid previous-format ticket is signed out
        // before this instance has had a chance to adopt it.
        using var revoke = Command(connection, transaction, """
            INSERT INTO member_sessions (session_hash, member_id, issued_at, last_seen_at, absolute_expires_at, revoked_at)
            SELECT @hash, id, @now, @now, @absolute, @now FROM members WHERE id = @member
            ON CONFLICT (session_hash) DO UPDATE SET revoked_at = excluded.revoked_at,
                link_provider = NULL, link_grant_hash = NULL, link_grant_expires_at = NULL
            WHERE member_sessions.member_id = excluded.member_id AND member_sessions.revoked_at IS NULL;
            """, ("@now", now), ("@absolute", now + (long)SessionAbsoluteLifetime.TotalSeconds),
            ("@member", memberId), ("@hash", hash));
        revoke.ExecuteNonQuery();
        transaction.Commit();
    }

    internal string? GrantProviderLink(string memberId, string sessionId, string provider, DateTimeOffset proofDeadline)
    {
        if (HashSessionSecret(sessionId) is not { } hash || !ExternalSignIn.SupportedProviders.Any(p => p.Scheme == provider))
            return null;
        using var connection = Open();
        using var transaction = BeginWrite(connection);
        var now = clock.GetUtcNow().ToUnixTimeSeconds();
        var deadline = proofDeadline.ToUnixTimeSeconds();
        if (deadline <= now || deadline > now + SignInLifetime.Seconds)
            return null;

        var grant = RandomNumberGenerator.GetBytes(32);
        using var update = Command(connection, transaction, $"""
            UPDATE member_sessions SET link_provider = @provider, link_grant_hash = @grant,
                link_grant_expires_at = CASE WHEN absolute_expires_at < @deadline THEN absolute_expires_at ELSE @deadline END
            WHERE {ActiveSession};
            """, ("@member", memberId), ("@hash", hash), ("@provider", provider), ("@grant", SHA256.HashData(grant)),
            ("@now", now), ("@idle_cutoff", now - (long)SessionIdleLifetime.TotalSeconds), ("@deadline", deadline));
        var granted = update.ExecuteNonQuery() == 1;
        transaction.Commit();
        return granted ? WebEncoders.Base64UrlEncode(grant) : null;
    }

    // The binding and the notice must commit in the same transaction as this one-use grant.
    private bool ConsumeProviderLinkGrant(DbConnection connection, DbTransaction transaction, string memberId,
        string sessionId, string provider, string grant)
    {
        if (HashSessionSecret(sessionId) is not { } hash || HashSessionSecret(grant) is not { } grantHash)
            return false;
        var now = clock.GetUtcNow().ToUnixTimeSeconds();
        using var consume = Command(connection, transaction, $"""
            UPDATE member_sessions SET link_provider = NULL, link_grant_hash = NULL, link_grant_expires_at = NULL
            WHERE {ActiveSession} AND link_provider = @provider AND link_grant_hash = @grant
              AND link_grant_expires_at > @now;
            """, ("@member", memberId), ("@hash", hash), ("@provider", provider), ("@grant", grantHash),
            ("@now", now), ("@idle_cutoff", now - (long)SessionIdleLifetime.TotalSeconds));
        return consume.ExecuteNonQuery() == 1;
    }

    private static byte[]? HashSessionSecret(string? value)
    {
        if (value is not { Length: 43 } || !value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
            return null;
        try
        {
            var bytes = WebEncoders.Base64UrlDecode(value);
            return bytes.Length == 32 && WebEncoders.Base64UrlEncode(bytes) == value ? SHA256.HashData(bytes) : null;
        }
        catch (FormatException)
        {
            return null;
        }
    }
}
