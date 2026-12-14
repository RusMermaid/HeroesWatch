"""Rehearse member storage and rollback against a disposable PostgreSQL cluster."""

import argparse
import json
import os
import re
import secrets
import shlex
import shutil
import sqlite3
import subprocess
import tempfile
import time
from contextlib import closing, contextmanager
from pathlib import Path

from account_access import BrowserSession, main_page_text, redirects_to
from game_navigation import site_url
from member_schema_drift import check_empty_schema_drift, check_schema_drift
from smtp_fixture import smtp_fixture


WEB = Path(__file__).resolve().parents[1]
DATABASE = "heroeswatch_members"
APP = "heroeswatch_members_app"
MIGRATOR = "heroeswatch_members_migrator"
ADMIN = "hw_fixture_admin"
OWNER = "heroeswatch_members_owner"
PAUSE_MIGRATION = WEB / "deploy" / "members" / "003-forum-update-pause.sql"
ARCHIVIST = "fixture-archivist@example.test"
EDITOR = "fixture-editor@example.test"
LINK_MAILBOX = "fixture-provider-link@example.test"
YANDEX_MAILBOX = "fixture-yandex@example.test"
YANDEX_SUBJECT = "synthetic-yandex-new-subject"
ARCHIVIST_URL = "/u/hero/PineArchivist"
EDITOR_URL = "/u/hero/HarbourEditor"
FIXTURE_ALIASES = ("ÉtoileArchivist", "RetiredLighthouse")
INVALID_ALIAS_KEY = "fixture-unrelated-alias-key"
SENTINELS = (ARCHIVIST, EDITOR, "synthetic-google-subject-archivist",
             "synthetic-google-subject-editor", "Private Fixture Lookout", "ephemeral-fixture-token",
             LINK_MAILBOX, "synthetic-google-subject-linked", YANDEX_MAILBOX, YANDEX_SUBJECT,
             *FIXTURE_ALIASES, INVALID_ALIAS_KEY)
PG_CONNECTION_KEYS = {"PGHOST", "PGPORT", "PGDATABASE", "PGUSER", "PGPASSFILE", "PGCONNECT_TIMEOUT"}


def run(command, *, env=None, stdin=None, failure=False, timeout=50):
    completed = subprocess.run([str(arg) for arg in command], input=stdin, env=env, text=True,
                               capture_output=True, timeout=timeout)
    if failure:
        assert completed.returncode != 0, f"{Path(command[0]).name} accepted an invalid operation"
        assert all(value not in completed.stdout + completed.stderr for value in SENTINELS), (
            "A rejected operation disclosed a private fixture value"
        )
    elif completed.returncode:
        # Errors from providers/processes can include private arguments. The rehearsal prints no raw logs.
        tool = Path(command[0]).name
        task = f" {command[2]}" if tool == "dotnet" and len(command) > 2 else ""
        raise RuntimeError(f"{tool}{task} failed with exit status {completed.returncode}")
    return completed.stdout.strip()


def private_file(path, content):
    with path.open("x", encoding="utf-8") as stream:
        path.chmod(0o600)
        stream.write(content + "\n")


def clean_environment():
    return {k: v for k, v in os.environ.items() if not k.upper().startswith("PG") and
            not k.casefold().replace("__", ":").startswith(("accounts:", "authentication:", "reputation:"))}


def query(environment, sql=None, *options, failure=False):
    return run(["psql", "-X", "-v", "ON_ERROR_STOP=1", "-Atq", *options], env=environment,
               stdin=sql, failure=failure)


@contextmanager
def new_cluster(work, bindir):
    directory = work / "pg"
    socket = work / "s"
    socket.mkdir(mode=0o700)
    environment = clean_environment()
    environment["PATH"] = str(bindir) + os.pathsep + environment["PATH"]
    environment |= {"PGHOST": str(socket), "PGPORT": "55439", "PGCONNECT_TIMEOUT": "5"}
    password = secrets.token_hex(24)
    initial_password = work / "init-password"
    admin_passfile = work / "admin.pgpass"
    private_file(initial_password, password)
    private_file(admin_passfile, f"*:{environment['PGPORT']}:*:{ADMIN}:{password}")
    admin = environment | {"PGDATABASE": "postgres", "PGUSER": ADMIN, "PGPASSFILE": str(admin_passfile)}
    try:
        run(["initdb", "--username", ADMIN, "--pwfile", initial_password, "--encoding", "UTF8",
             "--locale", "C", "--auth-local=scram-sha-256", "--auth-host=reject", "-D", directory], env=admin)
    finally:
        initial_password.unlink()
    # The socket directory is private and this cluster never listens on TCP.
    (directory / "pg_hba.conf").write_text(
        f"local all {ADMIN} scram-sha-256\nlocal {DATABASE} {APP},{MIGRATOR} scram-sha-256\nlocal all all reject\n",
        encoding="ascii",
    )
    run(["pg_ctl", "-D", directory, "-l", work / "postgres.log", "-w", "start", "-o",
         f"-h '' -k {shlex.quote(str(socket))} -p {environment['PGPORT']}"], env=admin)
    try:
        schema = WEB / "deploy" / "members"
        for _ in range(2):
            query(admin, None, "-v", "dedicated_members_cluster=1", "-f", schema / "bootstrap.sql")
        role_environments = {}
        credentials = {}
        for name, role in (("app", APP), ("migrator", MIGRATOR)):
            password = secrets.token_hex(24)
            query(admin, f"SET password_encryption = 'scram-sha-256'; ALTER ROLE {role} PASSWORD '{password}';")
            file = work / f"{name}.npgsql"
            private_file(file, f"Host={socket};Port={environment['PGPORT']};Database={DATABASE};"
                         f"Username={role};Password={password}")
            credentials[name] = file
            passfile = work / f"{name}.pgpass"
            private_file(passfile, f"{socket}:{environment['PGPORT']}:{DATABASE}:{role}:{password}")
            role_environments[name] = environment | {"PGDATABASE": DATABASE, "PGUSER": role,
                                                     "PGPASSFILE": str(passfile)}
        for _ in range(2):
            for migration in ("001-schema.sql", "002-session-security.sql"):
                query(role_environments["migrator"], None, "-f", schema / migration)
        check_pause_upgrade(role_environments["migrator"], role_environments["app"])
        role_environments["admin"] = admin | {"PGDATABASE": DATABASE}
        yield credentials, role_environments
    finally:
        run(["pg_ctl", "-D", directory, "-w", "stop", "-m", "fast"], env=admin)


def check_pause_upgrade(migrator, app):
    # Only the disposable cluster created by new_cluster reaches this populated v2 upgrade.
    query(app, None, "-f", PAUSE_MIGRATION, failure=True)
    query(migrator, """
        INSERT INTO member_private.members VALUES
            ('paused', 'paused@example.test'), ('active', 'active@example.test');
        INSERT INTO member_private.member_forum_reputation
            (member_id, followed_handle, quality_points, red_stars, captured_at, failed_at,
             next_attempt_at, lease_token, authenticated_source) VALUES
            ('paused', 'Saved source', 4, 3, 10, NULL, 101, NULL, 1),
            ('active', 'Other source', 2, 4, 20, 30, 202, 'ephemeral-fixture-token', 0);
        INSERT INTO member_private.member_forum_public_privacy VALUES ('paused');
        INSERT INTO member_private.saved_community_profiles VALUES ('paused', 'Saved source');
    """)
    unchanged = """
        SELECT (SELECT count(*) FROM member_private.members) = 2
            AND (SELECT version FROM member_private.schema_version) = 2
            AND (SELECT member_id FROM member_private.member_forum_public_privacy) = 'paused'
            AND (SELECT handle FROM member_private.saved_community_profiles WHERE member_id='paused') = 'Saved source'
            AND EXISTS (SELECT 1 FROM member_private.member_forum_reputation WHERE member_id='paused'
                AND followed_handle='Saved source' AND quality_points=4 AND red_stars=3 AND captured_at=10
                AND failed_at IS NULL AND next_attempt_at=101 AND lease_token IS NULL AND authenticated_source=1)
            AND EXISTS (SELECT 1 FROM member_private.member_forum_reputation WHERE member_id='active'
                AND followed_handle='Other source' AND quality_points=2 AND red_stars=4 AND captured_at=20
                AND failed_at=30 AND next_attempt_at=202 AND lease_token='ephemeral-fixture-token'
                AND authenticated_source=0 AND updates_paused=0)
    """
    query(migrator, None, "-f", PAUSE_MIGRATION)
    assert query(app, unchanged + " AND (SELECT sum(updates_paused) FROM member_private.member_forum_reputation)=0") == "t"
    query(app, "UPDATE member_private.member_forum_reputation SET updates_paused=1 WHERE member_id='paused'")
    query(migrator, None, "-f", PAUSE_MIGRATION)
    for assignment, violation in (("updates_paused=2", "check_violation"), ("updates_paused=NULL", "not_null_violation"),
                                  ("lease_token='ephemeral-fixture-token'", "check_violation")):
        query(app, f"""
            DO $test$ BEGIN
                UPDATE member_private.member_forum_reputation SET {assignment} WHERE member_id='paused';
                RAISE EXCEPTION 'Invalid pause or lease accepted';
            EXCEPTION WHEN {violation} THEN NULL;
            END $test$;
        """)
    assert query(app, unchanged + " AND (SELECT sum(updates_paused) FROM member_private.member_forum_reputation)=1") == "t"
    query(migrator, "DELETE FROM member_private.members WHERE id IN ('paused','active')")


def assert_private_fixture_file(file):
    assert file.resolve(strict=True) == file and file.is_file()
    info = file.stat()
    assert info.st_mode & 0o077 == 0 and info.st_uid == os.geteuid()


def prepared_role_environment(stage, name, role, trusted_environment):
    # The fixture supplies connection settings only. Its files cannot select binaries or libraries.
    file = stage / f"{name}.env"
    assert_private_fixture_file(file)
    connection = {}
    for line in file.read_text(encoding="utf-8").splitlines():
        fields = shlex.split(line, comments=True)
        if not fields:
            continue
        prefix, *assignments = fields
        assert prefix == "export"
        for assignment in assignments:
            key, value = assignment.split("=", 1)
            if key in PG_CONNECTION_KEYS:
                assert key not in connection
                connection[key] = value
    socket = stage / "socket"
    assert connection["PGHOST"] == str(socket) and socket.resolve(strict=True) == socket and socket.is_dir()
    assert connection["PGDATABASE"] == DATABASE and connection["PGUSER"] == role
    passfile = stage / f"{name}.pgpass"
    assert connection["PGPASSFILE"] == str(passfile)
    assert_private_fixture_file(passfile)
    assert 1 <= int(connection["PGPORT"]) <= 65535
    assert 1 <= int(connection.get("PGCONNECT_TIMEOUT", "5")) <= 30
    return trusted_environment | connection


@contextmanager
def prepared_fixture(stage, bindir=None):
    # The supplied instance must be an explicitly prepared, empty fixture on a private temporary socket.
    stage = stage.resolve(strict=True)
    assert stage.is_relative_to(Path(tempfile.gettempdir()).resolve())
    assert stage.stat().st_mode & 0o077 == 0 and stage.stat().st_uid == os.geteuid()
    trusted = clean_environment()
    if bindir is not None:
        trusted["PATH"] = str(bindir.resolve(strict=True)) + os.pathsep + trusted["PATH"]
    credentials, roles = {}, {}
    for name, role in (("app", APP), ("migrator", MIGRATOR)):
        settings = prepared_role_environment(stage, name, role, trusted)
        file = stage / f"{name}.npgsql"
        assert_private_fixture_file(file)
        dsn = dict(part.split("=", 1) for part in file.read_text().strip().split(";") if part)
        assert dsn["Host"] == settings["PGHOST"] and dsn["Port"] == settings["PGPORT"]
        assert dsn["Database"] == DATABASE and dsn["Username"] == role
        credentials[name], roles[name] = file, settings
    yield credentials, roles


def check_prepared_environment(work):
    """Parse a synthetic configuration only. Do not launch anything from its paths."""
    stage = work / "prepared-settings"
    stage.mkdir(mode=0o700)
    (stage / "socket").mkdir(mode=0o700)
    passfile = stage / "app.pgpass"
    private_file(passfile, "synthetic-login-data")
    fixture = stage / "app.env"
    connection = (f"export PGHOST={shlex.quote(str(stage / 'socket'))} PGPORT=55439 "
                  f"PGDATABASE={DATABASE} PGUSER={APP}")
    untrusted = "export PATH=/fixture/bin LD_LIBRARY_PATH=/fixture/lib PGOPTIONS=-fixture PGSERVICE=fixture"
    private_file(fixture, f"{connection} PGPASSFILE={shlex.quote(str(passfile))}\n{untrusted}")
    trusted = clean_environment() | {"PATH": "/trusted/bin", "LD_LIBRARY_PATH": "/trusted/lib"}
    parsed = prepared_role_environment(stage, "app", APP, trusted)
    assert {k: v for k, v in parsed.items() if k not in PG_CONNECTION_KEYS} == trusted
    assert parsed["PGPASSFILE"] == str(passfile) and parsed["PGHOST"] == str(stage / "socket")
    outside = work / "outside.pgpass"
    private_file(outside, "unrelated-synthetic-data")
    fixture.write_text(f"{connection} PGPASSFILE={shlex.quote(str(outside))}", encoding="utf-8")
    try:
        prepared_role_environment(stage, "app", APP, trusted)
    except AssertionError:
        return
    raise AssertionError("Prepared fixture accepted a passfile outside its private directory")


def check_grants(roles):
    app = roles["app"]
    assert query(app, """
        SELECT current_user = 'heroeswatch_members_app'
          AND current_database() = 'heroeswatch_members'
          AND NOT has_database_privilege(current_user, 'postgres', 'CONNECT')
          AND NOT has_database_privilege(current_user, current_database(), 'CREATE,TEMPORARY')
          AND NOT has_schema_privilege(current_user, 'member_private', 'CREATE')
          AND NOT has_schema_privilege(current_user, 'member_public', 'CREATE')
          AND NOT has_table_privilege(current_user, 'member_private.member_statuses', 'INSERT,UPDATE,DELETE')
          AND NOT has_table_privilege(current_user, 'member_private.reputation_awards', 'INSERT,UPDATE,DELETE')
          AND NOT has_table_privilege(current_user, 'member_private.community_roster', 'INSERT,UPDATE,DELETE')
          AND NOT pg_has_role(current_user, 'heroeswatch_members_migrator', 'MEMBER')
          AND EXISTS (SELECT 1 FROM pg_roles WHERE rolname = current_user AND NOT
            (rolsuper OR rolcreaterole OR rolbypassrls OR rolcreatedb OR rolreplication));
    """) == "t", "Runtime member privileges are broader than the intended application operations"
    assert query(app, """
        SELECT string_agg(column_name, ',' ORDER BY ordinal_position) FROM information_schema.columns
        WHERE table_schema = 'member_private' AND table_name = 'external_logins';
    """) == "provider,subject,member_id", "The provider table must not keep passwords or OAuth tokens"
    assert query(roles["migrator"], """
        SELECT current_user = 'heroeswatch_members_migrator'
          AND current_database() = 'heroeswatch_members'
          AND NOT has_database_privilege(current_user, 'postgres', 'CONNECT')
          AND EXISTS (SELECT 1 FROM pg_roles WHERE rolname = current_user AND NOT
            (rolsuper OR rolcreaterole OR rolbypassrls OR rolcreatedb OR rolreplication));
    """) == "t", "The migration role must not administer PostgreSQL"


def request_email_code(base, inbox, address):
    browser = BrowserSession(base)
    redirects_to(browser.submit("/login", "SendCode", {"Email": address}), "/login", "request a fixture code")
    return browser, inbox.read_code(address)


def consume_email_code(browser, code):
    redirects_to(browser.submit("/login", "Verify", {"Code": code}), "/account", "consume a fixture code")


def email_sign_in(base, inbox, address):
    browser, code = request_email_code(base, inbox, address)
    consume_email_code(browser, code)
    return browser


def browser_check(base, owner, own_url, other_url):
    response = owner.request("/account")
    assert response.status == 200 and "no-store" in response.cache_control
    assert "Account settings" in main_page_text(response)
    assert own_url in response.page.hrefs("#main-content"), "The restored session should retain its stable public identity"
    assert ARCHIVIST not in main_page_text(response) and EDITOR not in main_page_text(response)
    guest = BrowserSession(base)
    redirects_to(guest.request("/account"), "/login", "deny anonymous access to Account settings")
    for session, url in ((guest, own_url), (guest, other_url), (owner, other_url)):
        public = session.request(url)
        assert public.status == 200 and "no-store" in public.cache_control
        assert "/account" not in public.page.hrefs("#main-content")
        assert all(value not in main_page_text(public) for value in SENTINELS)
        assert [item.text for item in public.page.select(".news-reputation-value", inside="#main-content")] == ["0"]


def sqlite_copy(source, target):
    with closing(sqlite3.connect(source.as_uri() + "?mode=ro", uri=True)) as original:
        with closing(sqlite3.connect(target)) as duplicate:
            original.backup(duplicate)


@contextmanager
def changed_fixture(environment, change, restore):
    query(environment, change)
    try:
        yield
    finally:
        query(environment, restore)


def malformed_sqlite_copy(database, destination, handle):
    sqlite_copy(database, destination)
    with closing(sqlite3.connect(destination)) as copy, copy:
        changed = copy.execute("UPDATE member_public_handles SET handle_key = ? WHERE handle = ?",
                               (INVALID_ALIAS_KEY, handle))
        assert changed.rowcount == 1


def assert_empty_member_tables(migrator):
    rows = query(migrator, """
        SELECT (SELECT count(*) FROM member_private.members)
            + (SELECT count(*) FROM member_private.member_statuses)
            + (SELECT count(*) FROM member_private.external_logins)
            + (SELECT count(*) FROM member_private.community_roster)
            + (SELECT count(*) FROM member_private.saved_community_profiles)
            + (SELECT count(*) FROM member_private.member_nicknames)
            + (SELECT count(*) FROM member_private.email_challenges)
            + (SELECT count(*) FROM member_private.email_issuance)
            + (SELECT count(*) FROM member_private.email_daily_admission)
            + (SELECT count(*) FROM member_private.member_forum_reputation)
            + (SELECT count(*) FROM member_private.reputation_awards)
            + (SELECT count(*) FROM member_private.member_sessions)
            + (SELECT count(*) FROM member_private.member_security_notifications)
            + (SELECT count(*) FROM member_private.member_forum_public_privacy)
            + (SELECT count(*) FROM member_public.member_public_profiles)
            + (SELECT count(*) FROM member_public.member_public_handles);
    """)
    assert rows == "0", "A refused import must leave every member table empty"


def check_checkpoint_upgrade(args, previous_version, transfer):
    directory = previous_version.with_suffix(".checkpoint")
    directory.mkdir(mode=0o700)
    checkpoint = directory / "accounts.sqlite3"
    sqlite_copy(previous_version, checkpoint)
    with site_url(args, extra_environment={"Accounts__Provider": "SQLiteEmergencyRollback"}, data_directory=directory):
        with closing(sqlite3.connect(checkpoint.as_uri() + "?mode=ro", uri=True)) as fixture:
            assert fixture.execute("PRAGMA user_version").fetchone() == (6,)
            assert fixture.execute("SELECT sum(updates_paused) FROM member_forum_reputation").fetchone() == (0,)
    # The upgraded checkpoint must match a direct import of the unchanged historical source.
    transfer("verify", checkpoint)


def check_v4_snapshot(args, database, work, transfer, migrator):
    previous_version = work / "previous-version.sqlite3"
    sqlite_copy(database, previous_version)
    with closing(sqlite3.connect(previous_version)) as fixture, fixture:
        # Reconstruct the exact former schema on a test copy. Use its old disconnect preference
        # to check that a still-verified member's public opt-out is inferred on import.
        fixture.executescript("""
            DROP TABLE member_security_notifications;
            DROP TABLE member_sessions;
            DROP TABLE member_forum_public_privacy;
            DROP TABLE email_daily_admission;
            DROP INDEX email_issuance_by_requester;
            DROP INDEX email_challenges_by_expiry;
            ALTER TABLE email_issuance DROP COLUMN requester_key;
            ALTER TABLE email_issuance DROP COLUMN admission_tier;
            ALTER TABLE member_forum_reputation DROP COLUMN updates_paused;
            ALTER TABLE member_forum_reputation DROP COLUMN authenticated_source;
            PRAGMA user_version = 4;
        """)
        withdrawn = fixture.execute("""
            UPDATE member_forum_reputation
            SET followed_handle = NULL, quality_points = NULL, red_stars = NULL, captured_at = NULL
            WHERE member_id = (SELECT id FROM members WHERE email = ?)
        """, (EDITOR,))
        assert withdrawn.rowcount == 1
    transfer("import", previous_version)
    transfer("verify", previous_version)
    with closing(sqlite3.connect(previous_version.as_uri() + "?mode=ro", uri=True)) as fixture:
        assert fixture.execute("PRAGMA user_version").fetchone() == (4,)
        assert not fixture.execute("SELECT 1 FROM sqlite_master WHERE name = 'member_sessions'").fetchone()
    assert query(migrator, """
        SELECT (SELECT count(*) FROM member_private.member_sessions)
             + (SELECT count(*) FROM member_private.member_security_notifications)
             + (SELECT count(*) FROM member_private.email_daily_admission)
    """) == "0"
    assert query(migrator, """
        SELECT count(*) FROM member_private.member_forum_public_privacy visibility
        JOIN member_public.member_public_profiles profile ON profile.member_id = visibility.member_id
        JOIN member_private.community_roster verified ON verified.claimed_member_id = visibility.member_id
        WHERE profile.canonical_handle = 'HarbourEditor'
    """) == "1", "Importing a legacy explicit disconnect honors the member's public privacy choice"
    assert query(migrator, "SELECT count(*) FROM member_private.member_forum_reputation WHERE authenticated_source <> 0") == "0"
    assert query(migrator, "SELECT count(*) FROM member_private.email_issuance WHERE requester_key IS NOT NULL OR admission_tier <> 0") == "0"
    assert query(migrator, "SELECT sum(updates_paused) FROM member_private.member_forum_reputation") == "0"
    check_checkpoint_upgrade(args, previous_version, transfer)
    clear_fixture_members(migrator)


def check_v5_snapshot(args, database, work, transfer, migrator):
    previous_version = work / "v5.sqlite3"
    sqlite_copy(database, previous_version)
    with closing(sqlite3.connect(previous_version)) as fixture, fixture:
        fixture.executescript("""
            ALTER TABLE member_forum_reputation DROP COLUMN updates_paused;
            PRAGMA user_version = 5;
        """)
        fixture.execute("INSERT INTO member_forum_public_privacy SELECT id FROM members WHERE email=?", (EDITOR,))
    transfer("import", previous_version)
    transfer("verify", previous_version)
    assert query(migrator, """
        SELECT (SELECT sum(updates_paused) FROM member_private.member_forum_reputation) = 0
            AND EXISTS (SELECT 1 FROM member_private.member_forum_reputation f
                JOIN member_private.member_forum_public_privacy p USING (member_id)
                WHERE f.authenticated_source=1 AND f.quality_points=4 AND f.red_stars=3 AND f.next_attempt_at>0)
    """) == "t", "The v5 source has no pauses and keeps its private reading, provenance, cooldown and opt-out"
    with closing(sqlite3.connect(previous_version.as_uri() + "?mode=ro", uri=True)) as fixture:
        assert fixture.execute("PRAGMA user_version").fetchone() == (5,)
    check_checkpoint_upgrade(args, previous_version, transfer)
    clear_fixture_members(migrator)


def clear_fixture_members(migrator):
    # Only the synthetic rows in the disposable cluster are cleared before the next rehearsal.
    query(migrator, """
        TRUNCATE member_private.members, member_private.member_statuses, member_private.external_logins,
            member_private.community_roster, member_private.saved_community_profiles, member_private.member_nicknames,
            member_private.email_challenges, member_private.email_issuance, member_private.email_daily_admission,
            member_private.member_forum_reputation,
            member_private.reputation_awards, member_private.member_sessions, member_private.member_security_notifications,
            member_private.member_forum_public_privacy, member_public.member_public_profiles, member_public.member_public_handles RESTART IDENTITY
    """)
    assert_empty_member_tables(migrator)


def revoke_session(base, browser):
    retained = BrowserSession(base, browser.cookies)
    redirects_to(browser.submit("/account", "Logout"), "/login", "sign out through Account settings")
    redirects_to(retained.request("/account"), "/login", "deny the retired session")
    return retained


def check_notification_retry(inbox, rolled_db):
    notice_id, body, accepted = inbox.read_notice(LINK_MAILBOX)
    assert not accepted
    assert notice_id.startswith("<heroeswatch-provider-") and notice_id.endswith("@example.test>")
    assert "Google was added as a sign-in method" in body
    assert all(value not in body for value in SENTINELS)
    assert not re.search(r"\b[0-9]{8}\b", body), "A notification must contain no sign-in code"

    deadline = time.monotonic() + 5
    with closing(sqlite3.connect(rolled_db)) as fixture:
        while time.monotonic() < deadline:
            retry = fixture.execute("""
                SELECT n.attempts, n.lease_token, n.lease_until, n.next_attempt_at
                FROM member_security_notifications n JOIN members m ON m.id = n.member_id
                WHERE m.email = ?
            """, (LINK_MAILBOX,)).fetchone()
            if retry is not None and retry[:3] == (1, None, None):
                break
            time.sleep(0.05)
        else:
            raise AssertionError("A refused delivery must release its lease and persist one attempt")
        assert retry[3] > int(time.time()) + 30, "Failure must delay the next submission"
        with fixture:
            fixture.execute("""
                UPDATE member_security_notifications SET next_attempt_at = 0
                WHERE member_id = (SELECT id FROM members WHERE email = ?)
            """, (LINK_MAILBOX,))
    same_id, same_body, accepted = inbox.read_notice(LINK_MAILBOX)
    assert accepted and (same_id, same_body) == (notice_id, body), "Retry must deliver the same event identity and notice"
    deadline = time.monotonic() + 5
    with closing(sqlite3.connect(rolled_db)) as fixture:
        while time.monotonic() < deadline:
            if fixture.execute("SELECT count(*) FROM member_security_notifications").fetchone() == (1,):
                break
            time.sleep(0.05)
        else:
            raise AssertionError("Accepted delivery must remove just the attempted notice")


def check_malformed_source(database, work, transfer, migrator):
    for index, handle in enumerate(FIXTURE_ALIASES):
        damaged = work / f"wrong-alias-{index}.sqlite3"
        malformed_sqlite_copy(database, damaged, handle)
        transfer("import", damaged, failure=True)
        assert_empty_member_tables(migrator)


def check_malformed_target(database, work, transfer, migrator):
    output = work / "refused-alias-output"
    output.mkdir(mode=0o700)
    for index, handle in enumerate(FIXTURE_ALIASES):
        matching_source = work / f"wrong-alias-{index}.sqlite3"
        # These fixed synthetic aliases have the expected C# uppercase, NFC key.
        with changed_fixture(migrator,
                f"UPDATE member_public.member_public_handles SET handle_key = '{INVALID_ALIAS_KEY}' WHERE handle = '{handle}'",
                f"UPDATE member_public.member_public_handles SET handle_key = '{handle.upper()}' WHERE handle = '{handle}'"):
            transfer("verify", matching_source, failure=True)
            transfer("export", output / "accounts.sqlite3", failure=True)
            assert not any(output.iterdir()), "An invalid target alias must leave no rollback output"
        transfer("verify", database)


def expect_refused_startup(args, settings, source):
    try:
        with site_url(args, extra_environment=settings, data_directory=source):
            raise AssertionError("The website accepted an unsuitable member schema or runtime role")
    except RuntimeError as error:
        log = str(error)
        assert "PostgreSQL member" in log and "role" in log
        assert all(value not in log for value in SENTINELS), "Rejected startup disclosed private fixture data"


def check_runtime_drift(args, roles, settings, source):
    cases = (
        (roles["migrator"], "ALTER TABLE member_private.member_forum_reputation ALTER COLUMN updates_paused SET DEFAULT 1",
         "ALTER TABLE member_private.member_forum_reputation ALTER COLUMN updates_paused SET DEFAULT 0"),
        (roles["migrator"], "ALTER TABLE member_private.member_forum_reputation DROP CONSTRAINT member_forum_reputation_pause_lease",
         """ALTER TABLE member_private.member_forum_reputation ADD CONSTRAINT member_forum_reputation_pause_lease
            CHECK (updates_paused = 0 OR lease_token IS NULL)"""),
        (roles["migrator"], f"GRANT UPDATE (status) ON member_private.member_statuses TO {APP}",
         f"REVOKE UPDATE (status) ON member_private.member_statuses FROM {APP}"),
        (roles["migrator"], "GRANT INSERT ON member_private.reputation_awards TO PUBLIC",
         "REVOKE INSERT ON member_private.reputation_awards FROM PUBLIC"),
        (roles["admin"], f"ALTER TABLE member_private.member_statuses OWNER TO {APP}",
         f"ALTER TABLE member_private.member_statuses OWNER TO {MIGRATOR}; "
         f"GRANT SELECT ON member_private.member_statuses TO {APP}"),
    )
    for role, change, restore in cases:
        with changed_fixture(role, change, restore):
            expect_refused_startup(args, settings, source)


def check_migration_privilege_drift(work, database, roles, transfer):
    output = work / "refused-policy-output"
    output.mkdir(mode=0o700)
    admin = roles["admin"]
    for change, restore in (
        (f"CREATE ROLE hw_fixture_parent NOLOGIN; GRANT hw_fixture_parent TO {MIGRATOR}",
         f"REVOKE hw_fixture_parent FROM {MIGRATOR}; DROP ROLE hw_fixture_parent"),
        (f"GRANT CREATE ON DATABASE {DATABASE} TO {MIGRATOR}",
         f"REVOKE CREATE ON DATABASE {DATABASE} FROM {MIGRATOR}"),
        (f"GRANT TEMPORARY ON DATABASE {DATABASE} TO PUBLIC",
         f"REVOKE TEMPORARY ON DATABASE {DATABASE} FROM PUBLIC"),
        (f"ALTER DATABASE {DATABASE} OWNER TO {MIGRATOR}",
         f"ALTER DATABASE {DATABASE} OWNER TO {OWNER}; GRANT CONNECT ON DATABASE {DATABASE} TO {APP}, {MIGRATOR}"),
    ):
        with changed_fixture(admin, change, restore):
            transfer("verify", database, failure=True)
            transfer("export", output / "accounts.sqlite3", failure=True)
            assert not any(output.iterdir()), "Excessive migration privileges must leave no rollback output"
        transfer("verify", database)
    with changed_fixture(roles["migrator"],
            """CREATE POLICY hw_fixture_visible ON member_public.member_public_handles USING (true);
               ALTER TABLE member_public.member_public_handles ENABLE ROW LEVEL SECURITY;
               ALTER TABLE member_public.member_public_handles FORCE ROW LEVEL SECURITY;""",
            """ALTER TABLE member_public.member_public_handles NO FORCE ROW LEVEL SECURITY;
               ALTER TABLE member_public.member_public_handles DISABLE ROW LEVEL SECURITY;
               DROP POLICY hw_fixture_visible ON member_public.member_public_handles;"""):
        transfer("verify", database, failure=True)
        transfer("export", output / "accounts.sqlite3", failure=True)
        assert not any(output.iterdir()), "Row security drift must leave no rollback output"
    transfer("verify", database)


def rehearse(args, work, credentials, roles):
    check_grants(roles)
    assert_empty_member_tables(roles["migrator"])
    source = work / "sqlite"
    state_path = work / "fixture-state.json"
    run(["dotnet", args.checks, "seed", source, state_path])
    state = json.loads(state_path.read_text())
    database = source / "accounts.sqlite3"

    def transfer(operation, path, *, credential=None, failure=False):
        return run(["dotnet", args.migration, operation, "--sqlite", path, "--postgres-file",
                    credential or credentials["migrator"], "--check-member", "PineArchivist=Founder",
                    "--check-member", "HarbourEditor=Founder"], failure=failure)

    if "admin" not in roles:
        # An empty external fixture may still have the original v2 schema.
        query(roles["migrator"], None, "-f", PAUSE_MIGRATION)
    check_rollback = ["dotnet", args.migration, "check-legacy-rollback", "--postgres-file", credentials["migrator"]]
    run(["dotnet", args.migration, "check-schema", "--postgres-file", credentials["migrator"]])
    run(check_rollback)
    if "admin" in roles:
        check_empty_schema_drift(query, roles["migrator"], transfer, database)
    check_v4_snapshot(args, database, work, transfer, roles["migrator"])
    check_v5_snapshot(args, database, work, transfer, roles["migrator"])
    with closing(sqlite3.connect(database)) as fixture, fixture:
        assert fixture.execute("PRAGMA user_version").fetchone() == (6,)
        assert fixture.execute("""
            UPDATE member_forum_reputation SET updates_paused=1 WHERE member_id=(SELECT id FROM members WHERE email=?)
        """, (ARCHIVIST,)).rowcount == 1
        for assignment in ("updates_paused=2", "updates_paused=NULL", "lease_token='ephemeral-fixture-token'"):
            try:
                fixture.execute(f"UPDATE member_forum_reputation SET {assignment} WHERE updates_paused=1")
            except sqlite3.IntegrityError:
                continue
            raise AssertionError("SQLite accepted an invalid pause or a legacy refresh lease")
        before_pause = fixture.execute("""
            SELECT followed_handle, quality_points, red_stars, captured_at, next_attempt_at, authenticated_source
            FROM member_forum_reputation WHERE updates_paused=1
        """).fetchone()
        assert before_pause and before_pause[4] > 0
    link_code = work / "provider-link-code"
    yandex_code = work / "yandex-code"
    mirrors = {LINK_MAILBOX: link_code, YANDEX_MAILBOX: yandex_code}
    with smtp_fixture(work, mirrors=mirrors, refuse_notice_once=LINK_MAILBOX) as (inbox, mail_environment):
        settings = {
            "DOTNET_ENVIRONMENT": "Development", "ASPNETCORE_ENVIRONMENT": "Development",
            "Accounts__Mail__DailyCodeLimit": "500",
            "Reputation__FounderMemberId": state["FirstId"], **mail_environment,
        }
        with site_url(args, extra_environment=settings, data_directory=source) as base:
            first = email_sign_in(base, inbox, ARCHIVIST)
            browser_check(base, first, ARCHIVIST_URL, EDITOR_URL)
            revoked_in_sqlite = revoke_session(base, email_sign_in(base, inbox, "sqlite-revoked@example.test"))
            bridge, bridge_code = request_email_code(base, inbox, "cutover-email-code@example.test")
        with closing(sqlite3.connect(database.as_uri() + "?mode=ro", uri=True)) as fixture:
            assert fixture.execute("SELECT SUM(issued_count) FROM email_daily_admission").fetchone() == (3,)

        transfer("import", database, credential=credentials["app"], failure=True)
        if "admin" in roles:
            check_malformed_source(database, work, transfer, roles["migrator"])
        transfer("import", database)
        transfer("verify", database)
        transfer("import", database)
        run(check_rollback, failure=True)
        assert query(roles["migrator"], "SELECT sum(updates_paused) FROM member_private.member_forum_reputation") == "1"
        assert query(roles["migrator"], """
            SELECT (SELECT count(*) FROM member_private.member_sessions WHERE revoked_at IS NOT NULL),
                   (SELECT count(*) FROM member_private.member_security_notifications WHERE provider = 'Yandex')
        """) == "1|1", "Both prior session revocation and the pending security event must migrate"
        assert query(roles["migrator"], "SELECT sum(issued_count) FROM member_private.email_daily_admission") == "3", (
            "The provider's daily admission budget must carry forward with the accounts"
        )
        divergent = work / "divergent.sqlite3"
        sqlite_copy(database, divergent)
        with sqlite3.connect(divergent) as divergent_store:
            divergent_store.execute("DELETE FROM email_issuance WHERE rowid = "
                                    "(SELECT min(rowid) FROM email_issuance WHERE email = 'pending-transfer@example.test')")
        transfer("verify", divergent, failure=True)
        transfer("import", divergent, failure=True)
        transfer("verify", database)

        postgres = settings | {"Accounts__Provider": "PostgreSQL",
                               "Accounts__PostgreSqlConnectionFile": str(credentials["app"])}
        if "admin" in roles:
            check_schema_drift(query, roles["admin"], roles["migrator"], transfer, database, work)
            check_malformed_target(database, work, transfer, roles["migrator"])
            check_runtime_drift(args, roles, postgres, source)
            check_migration_privilege_drift(work, database, roles, transfer)
        with site_url(args, extra_environment=postgres, data_directory=source) as base:
            browser_check(base, BrowserSession(base, first.cookies), ARCHIVIST_URL, EDITOR_URL)
            redirects_to(BrowserSession(base, revoked_in_sqlite.cookies).request("/account"), "/login",
                         "a session revoked before cutover stays revoked on PostgreSQL")
            second = email_sign_in(base, inbox, EDITOR)
            browser_check(base, second, EDITOR_URL, ARCHIVIST_URL)
            consume_email_code(BrowserSession(base, bridge.cookies), bridge_code)
            revoked_in_postgres = revoke_session(base, email_sign_in(base, inbox, "postgres-revoked@example.test"))

        run(["dotnet", args.checks, "postgres", source, state_path, credentials["app"]],
            env=clean_environment() | mail_environment | {
                "HEROESWATCH_FIXTURE_PROVIDER_LINK_CODE_FILE": str(link_code),
                "HEROESWATCH_FIXTURE_YANDEX_CODE_FILE": str(yandex_code),
            })
        assert query(roles["migrator"], """
            SELECT n.provider, n.attempts FROM member_private.member_security_notifications n
            JOIN member_private.members m ON m.id = n.member_id WHERE m.email = 'fixture-provider-link@example.test'
        """) == "Google|0", "The new provider binding must enqueue one pending notification"
        assert query(roles["migrator"], "SELECT count(*) FROM member_private.member_security_notifications") == "2", (
            "Ordinary or repeated provider sign-in and a refused provider link must create no additional notices"
        )
        # The OAuth fixture deliberately advanced its own clock to check five-minute expiry.
        # Issue this separate live-clock proof afterwards and leave the notices pending until rollback.
        query(roles["migrator"], """
            UPDATE member_private.member_security_notifications SET next_attempt_at = created_at + 86400
            WHERE member_id = (SELECT id FROM member_private.members WHERE email = 'fixture-provider-link@example.test')
        """)
        with site_url(args, extra_environment=postgres, data_directory=source) as base:
            before_rollback, rollback_code = request_email_code(base, inbox, "rollback-email-code@example.test")
        rollback = work / "rollback"
        rollback.mkdir(mode=0o700)
        rolled_db = rollback / "accounts.sqlite3"
        transfer("export", rolled_db)
        transfer("verify", rolled_db)
        transfer("export", rolled_db, failure=True)
        transfer("verify", database, failure=True)
        assert rolled_db.stat().st_mode & 0o077 == 0
        shutil.copytree(source / "keys", rollback / "keys", copy_function=shutil.copy2)
        if (source / "handoffs").is_dir():
            shutil.copytree(source / "handoffs", rollback / "handoffs", copy_function=shutil.copy2)
        run(["dotnet", args.checks, "rollback", rollback, state_path])
        with closing(sqlite3.connect(rolled_db)) as fixture, fixture:
            assert fixture.execute("PRAGMA user_version").fetchone() == (6,)
            assert fixture.execute("""
                SELECT followed_handle, quality_points, red_stars, captured_at, next_attempt_at, authenticated_source
                FROM member_forum_reputation
                WHERE member_id=(SELECT id FROM members WHERE email=?) AND updates_paused=1 AND lease_token IS NULL
            """, (ARCHIVIST,)).fetchone() == before_pause, "The original paused source and exact deadline must round-trip"
            assert fixture.execute("""
                SELECT count(*) FROM external_logins x JOIN members m ON m.id = x.member_id
                WHERE x.provider = 'Yandex' AND x.subject = ? AND m.email = ?
            """, (YANDEX_SUBJECT, YANDEX_MAILBOX)).fetchone() == (1,), "New Yandex identity survives rollback"
            assert fixture.execute("""
                SELECT count(*) FROM member_sessions s JOIN members m ON m.id = s.member_id
                WHERE s.revoked_at IS NOT NULL AND m.email IN (?, ?)
            """, ("sqlite-revoked@example.test", "postgres-revoked@example.test")).fetchone() == (2,)
            changed = fixture.execute("""
                UPDATE member_security_notifications SET next_attempt_at = 0
                WHERE member_id = (SELECT id FROM members WHERE email = ?)
            """, (LINK_MAILBOX,))
            assert changed.rowcount == 1, "A still-pending provider notice survives PostgreSQL rollback"
            assert fixture.execute("SELECT SUM(issued_count) FROM email_daily_admission").fetchone() == (6,)
        rollback_settings = settings | {"Accounts__Provider": "SQLiteEmergencyRollback"}
        with site_url(args, extra_environment=rollback_settings, data_directory=rollback) as base:
            browser_check(base, BrowserSession(base, first.cookies), ARCHIVIST_URL, EDITOR_URL)
            browser_check(base, BrowserSession(base, second.cookies), EDITOR_URL, ARCHIVIST_URL)
            for revoked in (revoked_in_sqlite, revoked_in_postgres):
                redirects_to(BrowserSession(base, revoked.cookies).request("/account"), "/login",
                             "no previously revoked session can reappear after rollback")
            consume_email_code(BrowserSession(base, before_rollback.cookies), rollback_code)
            check_notification_retry(inbox, rolled_db)
    print("Verified synthetic SQLite to PostgreSQL cutover, PostgreSQL member flows and complete rollback.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--published", type=Path, required=True)
    parser.add_argument("--migration", type=Path, required=True, help="Built MemberMigration.dll")
    parser.add_argument("--checks", type=Path, required=True, help="Built HeroesWatch.MemberPostgresChecks.dll")
    parser.add_argument("--postgres-bindir", type=Path, help="Trusted PostgreSQL tool directory")
    parser.add_argument("--prepared-fixture", type=Path, help="A private, disposable staging-helper cluster")
    args = parser.parse_args()
    if args.postgres_bindir is None and args.prepared_fixture is None:
        parser.error("supply --postgres-bindir to create a disposable cluster or use --prepared-fixture")
    args.base_url = None
    os.umask(0o077)
    with tempfile.TemporaryDirectory(prefix="hwpg-") as root:
        work = Path(root)
        check_prepared_environment(work)
        cluster = (new_cluster(work, args.postgres_bindir) if args.prepared_fixture is None else
                   prepared_fixture(args.prepared_fixture, args.postgres_bindir))
        with cluster as (credentials, roles):
            rehearse(args, work, credentials, roles)
