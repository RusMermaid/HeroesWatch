\set ON_ERROR_STOP on

BEGIN;
SET LOCAL search_path = pg_catalog, member_private, member_public;
SELECT pg_advisory_xact_lock(1213683533, 1);
DO $guard$
BEGIN
    IF current_database() <> 'heroeswatch_members' OR current_user <> 'heroeswatch_members_migrator'
       OR (SELECT count(*) = 1 AND min(version) IN (1, 2) FROM member_private.schema_version) IS NOT TRUE THEN
        RAISE EXCEPTION 'Run member migration 001 first, then run 002 as the member migrator on heroeswatch_members';
    END IF;
END
$guard$;
SELECT version = 1 AS upgrade_sessions FROM member_private.schema_version
\gset
\if :upgrade_sessions
    ALTER TABLE member_private.member_forum_reputation ADD COLUMN authenticated_source integer NOT NULL DEFAULT 0
        CHECK (authenticated_source IN (0, 1));
    CREATE TABLE member_private.member_forum_public_privacy (
        member_id text PRIMARY KEY REFERENCES member_private.members(id) ON DELETE CASCADE
    );
    INSERT INTO member_private.member_forum_public_privacy(member_id)
    SELECT f.member_id FROM member_private.member_forum_reputation f
    JOIN member_private.community_roster r ON r.claimed_member_id = f.member_id WHERE f.followed_handle IS NULL;

    ALTER TABLE member_private.email_issuance ADD COLUMN requester_key text
        CHECK (requester_key IS NULL OR requester_key ~ '^[0-9a-f]{64}$');
    ALTER TABLE member_private.email_issuance ADD COLUMN admission_tier integer NOT NULL DEFAULT 0
        CHECK (admission_tier IN (0, 1, 2));
    CREATE INDEX email_issuance_by_requester ON member_private.email_issuance(requester_key, issued_at);
    CREATE INDEX email_challenges_by_expiry ON member_private.email_challenges(expires_at);

    CREATE TABLE member_private.email_daily_admission (
        bucket_start bigint NOT NULL CHECK (bucket_start >= 0 AND bucket_start % 300 = 0),
        admission_tier integer NOT NULL CHECK (admission_tier IN (0, 1, 2)),
        issued_count integer NOT NULL CHECK (issued_count BETWEEN 1 AND 240),
        PRIMARY KEY (bucket_start, admission_tier)
    );

    CREATE TABLE member_private.member_sessions (
        session_hash bytea PRIMARY KEY CHECK (octet_length(session_hash) = 32),
        member_id text NOT NULL REFERENCES member_private.members(id) ON DELETE CASCADE,
        issued_at bigint NOT NULL,
        last_seen_at bigint NOT NULL CHECK (last_seen_at >= issued_at),
        absolute_expires_at bigint NOT NULL CHECK (absolute_expires_at > issued_at),
        revoked_at bigint,
        link_provider text,
        link_grant_hash bytea,
        link_grant_expires_at bigint,
        CHECK (
            (link_provider IS NULL AND link_grant_hash IS NULL AND link_grant_expires_at IS NULL)
            OR (link_provider IS NOT NULL AND link_provider IN ('Google', 'Yandex')
                AND link_grant_hash IS NOT NULL AND octet_length(link_grant_hash) = 32
                AND link_grant_expires_at IS NOT NULL)
        )
    );
    CREATE INDEX member_sessions_expiry ON member_private.member_sessions(absolute_expires_at);
    CREATE INDEX member_sessions_by_member ON member_private.member_sessions(member_id);

    CREATE TABLE member_private.member_security_notifications (
        event_id text PRIMARY KEY,
        member_id text NOT NULL REFERENCES member_private.members(id) ON DELETE CASCADE,
        provider text NOT NULL CHECK (provider IN ('Google', 'Yandex')),
        created_at bigint NOT NULL,
        next_attempt_at bigint NOT NULL,
        attempts integer NOT NULL DEFAULT 0 CHECK (attempts >= 0),
        lease_token text,
        lease_until bigint,
        CHECK ((lease_token IS NULL) = (lease_until IS NULL))
    );
    CREATE INDEX member_security_notifications_due
        ON member_private.member_security_notifications(next_attempt_at, created_at, event_id);
    CREATE INDEX member_security_notifications_by_member ON member_private.member_security_notifications(member_id);
    UPDATE member_private.schema_version SET version = 2 WHERE version = 1;
\endif

REVOKE ALL PRIVILEGES ON TABLE member_private.member_sessions, member_private.member_security_notifications,
    member_private.member_forum_public_privacy, member_private.email_daily_admission
    FROM PUBLIC, heroeswatch_members_app;
GRANT SELECT, INSERT, DELETE ON member_private.member_sessions, member_private.member_security_notifications,
    member_private.member_forum_public_privacy, member_private.email_daily_admission
    TO heroeswatch_members_app;
GRANT UPDATE (issued_count) ON member_private.email_daily_admission TO heroeswatch_members_app;
GRANT UPDATE (last_seen_at, revoked_at, link_provider, link_grant_hash, link_grant_expires_at)
    ON member_private.member_sessions TO heroeswatch_members_app;
GRANT UPDATE (attempts, next_attempt_at, lease_token, lease_until)
    ON member_private.member_security_notifications TO heroeswatch_members_app;
COMMIT;
