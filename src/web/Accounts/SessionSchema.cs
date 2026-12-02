using System.Data.Common;

namespace HeroesWatch.Web.Accounts;

public sealed partial class AccountStore
{
    private static void InitializeSessionSecurity(DbConnection connection, DbTransaction transaction)
    {
        using var create = Command(connection, transaction, """
            ALTER TABLE member_forum_reputation ADD COLUMN authenticated_source INTEGER NOT NULL DEFAULT 0
                CHECK (authenticated_source IN (0, 1));
            CREATE TABLE member_forum_public_privacy (
                member_id TEXT PRIMARY KEY NOT NULL REFERENCES members(id) ON DELETE CASCADE
            );
            -- A previous, explicit empty follow decision for an approved member is the conservative withdrawal.
            INSERT INTO member_forum_public_privacy(member_id)
            SELECT f.member_id FROM member_forum_reputation f
            JOIN community_roster r ON r.claimed_member_id = f.member_id WHERE f.followed_handle IS NULL;

            ALTER TABLE email_issuance ADD COLUMN requester_key TEXT
                CHECK (requester_key IS NULL OR (length(requester_key) = 64 AND requester_key NOT GLOB '*[^0-9a-f]*'));
            ALTER TABLE email_issuance ADD COLUMN admission_tier INTEGER NOT NULL DEFAULT 0
                CHECK (admission_tier IN (0, 1, 2));
            CREATE INDEX email_issuance_by_requester ON email_issuance(requester_key, issued_at);
            CREATE INDEX email_challenges_by_expiry ON email_challenges(expires_at);

            CREATE TABLE email_daily_admission (
                bucket_start INTEGER NOT NULL CHECK (typeof(bucket_start) = 'integer' AND bucket_start >= 0 AND bucket_start % 300 = 0),
                admission_tier INTEGER NOT NULL CHECK (admission_tier IN (0, 1, 2)),
                issued_count INTEGER NOT NULL CHECK (typeof(issued_count) = 'integer' AND issued_count BETWEEN 1 AND 240),
                PRIMARY KEY (bucket_start, admission_tier)
            );

            CREATE TABLE member_sessions (
                session_hash BLOB PRIMARY KEY NOT NULL CHECK (typeof(session_hash) = 'blob' AND length(session_hash) = 32),
                member_id TEXT NOT NULL REFERENCES members(id) ON DELETE CASCADE,
                issued_at INTEGER NOT NULL,
                last_seen_at INTEGER NOT NULL CHECK (last_seen_at >= issued_at),
                absolute_expires_at INTEGER NOT NULL CHECK (absolute_expires_at > issued_at),
                revoked_at INTEGER,
                link_provider TEXT,
                link_grant_hash BLOB,
                link_grant_expires_at INTEGER,
                CHECK (
                    (link_provider IS NULL AND link_grant_hash IS NULL AND link_grant_expires_at IS NULL)
                    OR (link_provider IS NOT NULL AND link_provider IN ('Google', 'Yandex')
                        AND typeof(link_grant_hash) = 'blob' AND length(link_grant_hash) = 32
                        AND link_grant_expires_at IS NOT NULL)
                )
            );
            CREATE INDEX member_sessions_expiry ON member_sessions(absolute_expires_at);
            CREATE INDEX member_sessions_by_member ON member_sessions(member_id);

            CREATE TABLE member_security_notifications (
                event_id TEXT PRIMARY KEY NOT NULL,
                member_id TEXT NOT NULL REFERENCES members(id) ON DELETE CASCADE,
                provider TEXT NOT NULL CHECK (provider IN ('Google', 'Yandex')),
                created_at INTEGER NOT NULL,
                next_attempt_at INTEGER NOT NULL,
                attempts INTEGER NOT NULL DEFAULT 0 CHECK (attempts >= 0),
                lease_token TEXT,
                lease_until INTEGER,
                CHECK ((lease_token IS NULL) = (lease_until IS NULL))
            );
            CREATE INDEX member_security_notifications_due
                ON member_security_notifications(next_attempt_at, created_at, event_id);
            CREATE INDEX member_security_notifications_by_member ON member_security_notifications(member_id);
            PRAGMA user_version = 5;
            """);
        create.ExecuteNonQuery();
    }
}
