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
ARCHIVIST = "fixture-archivist@example.test"
EDITOR = "fixture-editor@example.test"
ARCHIVIST_URL = "/u/hero/PineArchivist"
EDITOR_URL = "/u/hero/HarbourEditor"
SENTINELS = (ARCHIVIST, EDITOR, "synthetic-google-subject-archivist",
             "synthetic-google-subject-editor", "Private Fixture Lookout", "ephemeral-fixture-token")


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
        yield credentials, role_environments
    finally:
        run(["pg_ctl", "-D", directory, "-w", "stop", "-m", "fast"], env=admin)


@contextmanager
def prepared_fixture(stage):
    # The supplied instance must be an explicitly prepared, empty fixture on a private temporary socket.
    # Accept the staging helper's protected env files without running shell code from them.
    stage = stage.resolve(strict=True)
    assert stage.is_relative_to(Path(tempfile.gettempdir()).resolve()) and stage.stat().st_mode & 0o077 == 0
    credentials, roles = {}, {}
    for name, role in (("app", APP), ("migrator", MIGRATOR)):
        settings = clean_environment()
        for line in (stage / f"{name}.env").read_text(encoding="utf-8").splitlines():
            prefix, *assignments = shlex.split(line)
            assert prefix == "export"
            for assignment in assignments:
                key, value = assignment.split("=", 1)
                assert key in {"PGHOST", "PGPORT", "PGDATABASE", "PGUSER", "PGPASSFILE",
                               "PGCONNECT_TIMEOUT", "PATH", "LD_LIBRARY_PATH"}
                settings[key] = value.replace("$PATH", settings["PATH"]) if key == "PATH" else value
        assert Path(settings["PGHOST"]).resolve(strict=True) == stage / "socket"
        assert settings["PGDATABASE"] == DATABASE and settings["PGUSER"] == role
        file = stage / f"{name}.npgsql"
        assert file.stat().st_mode & 0o077 == 0
        dsn = dict(part.split("=", 1) for part in file.read_text().strip().split(";") if part)
        assert dsn["Host"] == settings["PGHOST"] and dsn["Port"] == settings["PGPORT"]
        assert dsn["Database"] == DATABASE and dsn["Username"] == role
        credentials[name], roles[name] = file, settings
    yield credentials, roles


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


def rehearse(args, work, credentials, roles):
    check_grants(roles)
    assert query(roles["migrator"], "SELECT count(*) FROM member_private.members;") == "0", (
        "The rehearsal requires an empty member database"
    )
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
    location = parser.add_mutually_exclusive_group(required=True)
    location.add_argument("--postgres-bindir", type=Path, help="Tools for creating a temporary cluster")
    location.add_argument("--prepared-fixture", type=Path, help="A private, disposable staging-helper cluster")
    args = parser.parse_args()
    args.base_url = None
    os.umask(0o077)
    with tempfile.TemporaryDirectory(prefix="hwpg-") as root:
        work = Path(root)
        cluster = new_cluster(work, args.postgres_bindir) if args.postgres_bindir else prepared_fixture(args.prepared_fixture)
        with cluster as (credentials, roles):
            rehearse(args, work, credentials, roles)
