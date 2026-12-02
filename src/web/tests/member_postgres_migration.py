"""Rehearse member storage and rollback against a disposable PostgreSQL cluster."""

import argparse
import json
import os
import secrets
import shlex
import shutil
import sqlite3
import subprocess
import tempfile
from contextlib import closing, contextmanager
from pathlib import Path

from account_access import BrowserSession, main_page_text, redirects_to
from game_navigation import site_url
from smtp_fixture import smtp_fixture


WEB = Path(__file__).resolve().parents[1]
DATABASE = "heroeswatch_members"
APP = "heroeswatch_members_app"
MIGRATOR = "heroeswatch_members_migrator"
ADMIN = "hw_fixture_admin"
OWNER = "heroeswatch_members_owner"
ARCHIVIST = "fixture-archivist@example.test"
EDITOR = "fixture-editor@example.test"
ARCHIVIST_URL = "/u/hero/PineArchivist"
EDITOR_URL = "/u/hero/HarbourEditor"
FIXTURE_ALIASES = ("ÉtoileArchivist", "RetiredLighthouse")
INVALID_ALIAS_KEY = "fixture-unrelated-alias-key"
SENTINELS = (ARCHIVIST, EDITOR, "synthetic-google-subject-archivist",
             "synthetic-google-subject-editor", "Private Fixture Lookout", "ephemeral-fixture-token",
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
            query(role_environments["migrator"], None, "-f", schema / "001-schema.sql")
        role_environments["admin"] = admin | {"PGDATABASE": DATABASE}
        yield credentials, role_environments
    finally:
        run(["pg_ctl", "-D", directory, "-w", "stop", "-m", "fast"], env=admin)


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
            + (SELECT count(*) FROM member_private.member_forum_reputation)
            + (SELECT count(*) FROM member_private.reputation_awards)
            + (SELECT count(*) FROM member_public.member_public_profiles)
            + (SELECT count(*) FROM member_public.member_public_handles);
    """)
    assert rows == "0", "A refused import must leave every member table empty"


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
            raise AssertionError("The website started with excessive runtime privileges")
    except RuntimeError as error:
        log = str(error)
        assert "PostgreSQL member" in log and "role" in log
        assert all(value not in log for value in SENTINELS), "Rejected startup disclosed private fixture data"


def check_runtime_privilege_drift(args, roles, settings, source):
    cases = (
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

    with smtp_fixture(work) as (inbox, mail_environment):
        settings = {
            "DOTNET_ENVIRONMENT": "Development", "ASPNETCORE_ENVIRONMENT": "Development",
            "Reputation__FounderMemberId": state["FirstId"], **mail_environment,
        }
        with site_url(args, extra_environment=settings, data_directory=source) as base:
            first = email_sign_in(base, inbox, ARCHIVIST)
            browser_check(base, first, ARCHIVIST_URL, EDITOR_URL)
            bridge, bridge_code = request_email_code(base, inbox, "cutover-email-code@example.test")

        transfer("import", database, credential=credentials["app"], failure=True)
        if "admin" in roles:
            check_malformed_source(database, work, transfer, roles["migrator"])
        transfer("import", database)
        transfer("verify", database)
        transfer("import", database)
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
            check_malformed_target(database, work, transfer, roles["migrator"])
            check_runtime_privilege_drift(args, roles, postgres, source)
            check_migration_privilege_drift(work, database, roles, transfer)
        with site_url(args, extra_environment=postgres, data_directory=source) as base:
            browser_check(base, BrowserSession(base, first.cookies), ARCHIVIST_URL, EDITOR_URL)
            second = email_sign_in(base, inbox, EDITOR)
            browser_check(base, second, EDITOR_URL, ARCHIVIST_URL)
            consume_email_code(BrowserSession(base, bridge.cookies), bridge_code)
            before_rollback, rollback_code = request_email_code(base, inbox, "rollback-email-code@example.test")

        run(["dotnet", args.checks, "postgres", source, state_path, credentials["app"]])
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
        with site_url(args, extra_environment=settings, data_directory=rollback) as base:
            browser_check(base, BrowserSession(base, first.cookies), ARCHIVIST_URL, EDITOR_URL)
            browser_check(base, BrowserSession(base, second.cookies), EDITOR_URL, ARCHIVIST_URL)
            consume_email_code(BrowserSession(base, before_rollback.cookies), rollback_code)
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
