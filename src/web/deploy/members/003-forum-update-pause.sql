\set ON_ERROR_STOP on

-- Keep the v2 compatibility marker and the existing per-table grants for both binaries.
BEGIN;
SET LOCAL search_path = pg_catalog;
SET LOCAL lock_timeout = '1s';
SET LOCAL statement_timeout = '5s';
SELECT pg_advisory_xact_lock(1213683533, 1);
DO $guard$
BEGIN
    IF current_database() <> 'heroeswatch_members' OR current_user <> 'heroeswatch_members_migrator'
       OR session_user <> current_user
       OR (SELECT count(*) = 1 AND min(version) = 2 FROM member_private.schema_version) IS NOT TRUE THEN
        RAISE EXCEPTION 'Run 003 as the member migrator on heroeswatch_members after migrations 001 and 002';
    END IF;
END
$guard$;

-- The second constraint also blocks a lease attempt from a pre-003 worker.
ALTER TABLE member_private.member_forum_reputation
    ADD COLUMN IF NOT EXISTS updates_paused integer NOT NULL DEFAULT 0
    CONSTRAINT member_forum_reputation_pause_value CHECK (updates_paused IN (0, 1))
    CONSTRAINT member_forum_reputation_pause_lease CHECK (updates_paused = 0 OR lease_token IS NULL);
COMMIT;
