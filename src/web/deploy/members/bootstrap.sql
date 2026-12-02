\set ON_ERROR_STOP on
\if :{?dedicated_members_cluster}
    \if :dedicated_members_cluster
    \else
        DO $guard$ BEGIN RAISE EXCEPTION 'A dedicated member cluster is required'; END $guard$;
    \endif
\else
    DO $guard$ BEGIN RAISE EXCEPTION 'Pass -v dedicated_members_cluster=1 only for a dedicated member cluster'; END $guard$;
\endif

-- Run as the cluster administrator on the dedicated instance's postgres database.
DO $guard$
BEGIN
    IF current_database() <> 'postgres' OR EXISTS (
        SELECT 1 FROM pg_database
        WHERE datname NOT IN ('postgres', 'template0', 'template1', 'heroeswatch_members')
    ) THEN
        RAISE EXCEPTION 'Refusing to bootstrap a cluster with unrelated databases';
    END IF;
END
$guard$;

BEGIN;
SELECT 'CREATE ROLE heroeswatch_members_owner NOLOGIN NOINHERIT'
WHERE NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'heroeswatch_members_owner')
\gexec
SELECT format('CREATE ROLE %I LOGIN NOINHERIT', wanted.role_name)
FROM (VALUES ('heroeswatch_members_app'), ('heroeswatch_members_migrator')) AS wanted(role_name)
WHERE NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = wanted.role_name)
\gexec

DO $roles$
BEGIN
    IF EXISTS (
        SELECT 1 FROM pg_roles AS r
        WHERE r.rolname IN ('heroeswatch_members_owner', 'heroeswatch_members_app', 'heroeswatch_members_migrator')
        AND (r.rolsuper OR r.rolbypassrls OR r.rolreplication OR r.rolcreaterole OR r.rolcreatedb OR r.rolinherit
             OR r.rolcanlogin = (r.rolname = 'heroeswatch_members_owner')
             OR EXISTS (SELECT 1 FROM pg_auth_members AS m WHERE m.member = r.oid))
    ) THEN
        RAISE EXCEPTION 'Existing member roles do not meet the privilege policy';
    END IF;
END
$roles$;
COMMIT;

SELECT 'CREATE DATABASE heroeswatch_members OWNER heroeswatch_members_owner TEMPLATE template0 ENCODING ''UTF8'' LC_COLLATE ''C'' LC_CTYPE ''C'' LOCALE_PROVIDER libc'
WHERE NOT EXISTS (SELECT 1 FROM pg_database WHERE datname = 'heroeswatch_members')
\gexec

DO $database$
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM pg_database
        WHERE datname = 'heroeswatch_members'
          AND datdba = (SELECT oid FROM pg_roles WHERE rolname = 'heroeswatch_members_owner')
          AND pg_encoding_to_char(encoding) = 'UTF8'
          AND datcollate = 'C' AND datctype = 'C' AND datlocprovider = 'c'
    ) THEN
        RAISE EXCEPTION 'Existing member database has an unexpected owner or locale';
    END IF;
END
$database$;

BEGIN;
REVOKE CONNECT, TEMPORARY ON DATABASE postgres, template1 FROM PUBLIC;
REVOKE ALL PRIVILEGES ON DATABASE heroeswatch_members FROM PUBLIC, heroeswatch_members_app, heroeswatch_members_migrator;
GRANT CONNECT ON DATABASE heroeswatch_members TO heroeswatch_members_app, heroeswatch_members_migrator;
ALTER DATABASE heroeswatch_members SET search_path = pg_catalog, member_private, member_public;
ALTER ROLE heroeswatch_members_app IN DATABASE heroeswatch_members SET search_path = pg_catalog, member_private, member_public;
ALTER ROLE heroeswatch_members_migrator IN DATABASE heroeswatch_members SET search_path = pg_catalog, member_private, member_public;
COMMIT;

\connect heroeswatch_members

BEGIN;
REVOKE ALL PRIVILEGES ON SCHEMA public FROM PUBLIC, heroeswatch_members_app, heroeswatch_members_migrator;
CREATE SCHEMA IF NOT EXISTS member_private AUTHORIZATION heroeswatch_members_migrator;
CREATE SCHEMA IF NOT EXISTS member_public AUTHORIZATION heroeswatch_members_migrator;
DO $schemas$
BEGIN
    IF (SELECT count(*) FROM pg_namespace AS n
        WHERE n.nspname IN ('member_private', 'member_public')
        AND n.nspowner = (SELECT oid FROM pg_roles WHERE rolname = 'heroeswatch_members_migrator')) <> 2 THEN
        RAISE EXCEPTION 'Existing member schemas have an unexpected owner';
    END IF;
END
$schemas$;
REVOKE ALL PRIVILEGES ON SCHEMA member_private, member_public FROM PUBLIC, heroeswatch_members_app;
GRANT USAGE ON SCHEMA member_private, member_public TO heroeswatch_members_app;

ALTER DEFAULT PRIVILEGES FOR ROLE heroeswatch_members_migrator REVOKE ALL ON TABLES FROM PUBLIC;
ALTER DEFAULT PRIVILEGES FOR ROLE heroeswatch_members_migrator REVOKE ALL ON SEQUENCES FROM PUBLIC;
ALTER DEFAULT PRIVILEGES FOR ROLE heroeswatch_members_migrator REVOKE EXECUTE ON FUNCTIONS FROM PUBLIC;
ALTER DEFAULT PRIVILEGES FOR ROLE heroeswatch_members_migrator REVOKE USAGE ON TYPES FROM PUBLIC;
COMMIT;
