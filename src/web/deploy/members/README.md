# Website member database

The production website requires an explicit PostgreSQL provider and uses the `heroeswatch_members` database on a dedicated instance. Its startup checks the database, schema version, runtime login and effective privileges. Development and isolated operator commands can use SQLite. The emergency rollback procedure below uses the same revocation-aware website binary. Use a separate service, data directory and socket from any game catalog instance. Never point the website or migration utility at the Heroes catalog.

## Provision a private PostgreSQL instance

Use PostgreSQL 16 or later, installed from the operating system's supported package source. Provision the instance without enabling a default public listener. If the host already contains a game catalog instance, use a separate cluster identifier, port, service and files. Use the following settings in the **member** cluster, replacing the sample socket path and port if required.

```ini
listen_addresses = ''
port = 55439
unix_socket_directories = '/run/heroeswatch-members-db'
unix_socket_group = 'heroeswatch-members-db'
unix_socket_permissions = 0770
password_encryption = 'scram-sha-256'
log_statement = 'none'
log_error_verbosity = 'terse'
log_parameter_max_length = 0
log_parameter_max_length_on_error = 0
```

On Ubuntu, package upgrades stop the version's clusters before replacing the binaries and then start `postgresql.service`. Before changing an existing installation, keep protected copies of the member `start.conf` and website provider drop-in and record the units' current enablement. Set the active line of `/etc/postgresql/16/heroeswatch_members/start.conf` to `auto` so the package starts the dedicated member cluster again. Keep `create_main_cluster = false` in `/etc/postgresql-common/createcluster.conf` to prevent creation of a default cluster. Preserve existing catalog cluster settings.

After setting the startup policy, reload systemd and inspect which clusters the package will start.

```sh
systemctl daemon-reload
systemctl show postgresql.service --property=Wants --value
```

On the production VPS the expected cluster is `postgresql@16-heroeswatch_members.service` alone. Once the list matches, run `systemctl enable --now postgresql.service`. The named member unit can keep its existing boot enablement. The package start-policy check `invoke-rc.d --query postgresql start 16` returns exit status 104 when allowed.

The member cluster runs under the `postgres` OS account. Keep its data directory mode `0700`. The rule in `/etc/tmpfiles.d/heroeswatch-members-db.conf` creates the private socket directory at boot with the fields below. The named cluster's `ExecStartPre=/usr/bin/systemd-tmpfiles --create /etc/tmpfiles.d/heroeswatch-members-db.conf` also applies the rule before each start.

```text
d /run/heroeswatch-members-db 2750 postgres heroeswatch-members-db -
```

Only the cluster OS account can replace the socket path. The website and authorized migration operators connect through the socket's group permissions. Keep the cluster administrator connection separate from the application and migration connections. A minimal member `pg_hba.conf` can use `peer` for the local cluster administrator and `scram-sha-256` for the two service roles. Install the first line with your actual cluster administrator name and peer mapping.

```text
local   all                   postgres                    peer
local   heroeswatch_members   heroeswatch_members_app      scram-sha-256
local   heroeswatch_members   heroeswatch_members_migrator scram-sha-256
local   all                   all                         reject
```

From the cluster administrator's private session, run the bootstrap against the member instance's `postgres` database. It rejects clusters containing unrelated databases and requires explicit confirmation of the dedicated cluster. It creates database ownership under a login-disabled role. Each operational login only gets access to the member database. Initialize the roles' independent passwords through `psql`'s `\password` prompt from the administrator session. Keep the passwords out of SQL files, shell history and command arguments.

```sh
psql -X -h /run/heroeswatch-members-db -p 55439 -d postgres \
    -v dedicated_members_cluster=1 -f src/web/deploy/members/bootstrap.sql
```

Run both numbered schema scripts in order using the restricted migration principal. Use the operator's mode-`0600` `PGPASSFILE`, or enter credentials at the prompt. Each script uses a transaction and an advisory lock. Both scripts can be reapplied. Script 002 upgrades version 1 to version 2 with the session registry, security notices, forum publication preferences, reading provenance and email admission fields. The current website and transfer utility require version 2.

```sh
psql -X -h /run/heroeswatch-members-db -p 55439 -d heroeswatch_members \
    -U heroeswatch_members_migrator -f src/web/deploy/members/001-schema.sql
psql -X -h /run/heroeswatch-members-db -p 55439 -d heroeswatch_members \
    -U heroeswatch_members_migrator -f src/web/deploy/members/002-session-security.sql
```

With writers paused, check the provisioned or restored database against the current catalog contract. Full data verification against the frozen SQLite snapshot is an additional cutover step.

```sh
member_migrator_connection_file=/etc/heroeswatch/members-migrator.connection
dotnet run --project src/web/tools/MemberMigration -- check-schema --postgres-file "$member_migrator_connection_file"
```

- `heroeswatch_members_app` handles website reads and writes. It cannot create objects, change member statuses, issue legacy awards, or add entries to the approved Heroes Community roster.
- `heroeswatch_members_migrator` owns the two member schemas and can copy, maintain or restore member records and manage member-only approval data. It has no cluster administration or ownership of the database itself.
- `member_private` contains verified email addresses, opaque provider/subject links, hashed email challenges, roster, private shortcuts, cached reputation and the legacy points ledger. The display-only `member_statuses` table uses `Member`, `Founder`, `CoFounder` or `Moderator`. An absent status is `Member`. These values carry no application permissions.
- `member_public` holds public names and permanent URL aliases. Aliases remain reserved when the original account is removed. The website's anonymous DTO exposes the display fields and a forum link and reading from the verified roster only. The runtime role needs both schemas to authenticate accounts. There is no anonymous database login.
- `member_private.member_sessions` holds the session-token digest, owner ID, absolute and idle timestamps, revocation and a short-lived provider-specific proof digest. The website can update the activity, revocation and proof columns. Session identity and issuance timestamps are immutable through the runtime role.
- `member_private.member_security_notifications` holds pending provider-link notices, identified by event, member and provider. The worker updates retry and lease columns and deletes delivered events. The recipient address comes from the existing member record.
- `member_private.member_forum_public_privacy` records publication withdrawal by member ID. The raw forum reading carries its transport provenance. Email issuance records may hold a pseudonymous requester key and an admission tier for quota accounting. The daily admission table holds five-minute buckets, tiers and counts without mailbox addresses.

The [defensive review](SECURITY-REVIEW.md) describes the protections and the regression checks.

## Configure or rehearse the application

Keep credentials, SQLite snapshots, journal sidecars and rollback destinations under protected directory ancestry. The Unix checks use `/usr/bin/id` and `/usr/bin/stat` to validate ownership and modes. They accept trusted sticky temporary directories. Review custom macOS Allow ACLs before using a path.

Store each Npgsql connection string in a private file owned by the effective operator or root. Give the website its runtime role's SCRAM password and keep the migration role's password in a separate operator file. Keep both connection files and their contents out of review artifacts. The application credential has the form below. The application checks the PostgreSQL schema at startup. The migration role applies schema changes.

```text
Host=/run/heroeswatch-members-db;Port=55439;Database=heroeswatch_members;Username=heroeswatch_members_app;Password=<private SCRAM password>
```

Keep `/etc/heroeswatch/members-app.connection` and `/etc/heroeswatch/members-migrator.connection` owned by root with mode `0600`. Systemd gives the website its app credential via `LoadCredential`. On this VPS, that copy has mode `0440`. The service's pre-start command installs a `0600` copy under a `0700` runtime directory owned by the service identity, so the application can verify file privacy. The runtime directory is removed when the service stops. Use the following `/etc/systemd/system/heroeswatch.service.d/95-members-provider.conf` drop-in for the website at cutover. On an existing installation, replace the earlier `Requires=` in the file that sets it and run `systemctl daemon-reload`.

```ini
[Unit]
Wants=postgresql@16-heroeswatch_members.service
After=postgresql@16-heroeswatch_members.service

[Service]
SupplementaryGroups=heroeswatch-members-db
RuntimeDirectory=heroeswatch-member-credentials
RuntimeDirectoryMode=0700
LoadCredential=members-app.connection:/etc/heroeswatch/members-app.connection
ExecStartPre=/usr/bin/install -m 0600 %d/members-app.connection /run/heroeswatch-member-credentials/members-app.connection
Environment=Accounts__Provider=PostgreSQL
Environment=Accounts__PostgreSqlConnectionFile=/run/heroeswatch-member-credentials/members-app.connection
```

The website's `Wants=` pulls in the member cluster at launch, and `After=` orders the website after the cluster startup. An upgrade can stop and start the database in separate steps while the website process keeps running. Member requests can fail until PostgreSQL accepts connections again. Starting the database leaves a deliberately stopped website down.

Keep `Accounts__DataDirectory` pointed at the existing private account directory. It holds the ASP.NET Data Protection key ring under `keys/` and encrypted, short-lived sign-in handoffs under `handoffs/`. Keep the existing Google client, Resend setup and founder badge identity configuration. The PostgreSQL connection contains no Google or email-relay credentials. Provider links preserve the provider and stable subject. Neither Google passwords nor OAuth tokens are stored in the member database.

Rehearse with a separate PostgreSQL cluster or an isolated database environment built exclusively for synthetic members. Use the same versioned SQL and account application with an isolated Data Protection key ring, private credentials, and loopback web and mail endpoints. Exercise the account flow, including code expiry, wrong-code limits, provider subject continuity, trusted email proof, duplicate rejection, public aliases and owner-only access. Use approved test identities for an interactive Google end-to-end check. Application fixtures test claim/linking behavior locally and do not prove a third-party Google exchange.

The [rehearsal workflow](../../../../.github/workflows/member-database.yml) builds the website and transfer tool, creates an isolated cluster, exercises sign-in and compares the rollback database. An empty, stopped staging instance is also available on the VPS at `/srv/heroeswatch/staging/member-postgres`. Its local `cluster` wrapper supports `start`, `status`, `psql app`, `psql migrator`, and `stop`. Use synthetic data for staging rehearsals.

### Verify member service recovery

After a deployment or PostgreSQL package upgrade, run the service and socket checks on the VPS. The private socket is accessible to the cluster owner and its designated group. The loopback health route confirms that ASP.NET is responding.

```sh
systemctl is-active postgresql.service
systemctl is-active postgresql@16-heroeswatch_members.service
systemctl is-active heroeswatch.service
runuser -u postgres -- pg_isready -h /run/heroeswatch-members-db -p 55439 -U postgres -d postgres
curl --fail --silent --show-error --max-time 10 http://127.0.0.1:5080/healthz
```

From outside the VPS, fetch a known public profile. Expect HTTP 200. This request reads the member store through the deployed application.

```sh
curl --fail --silent --show-error --max-time 10 --output /dev/null \
    --write-out 'Public member profile HTTP %{http_code}\n' https://heroeswatch.net/u/hero/Dj
```

Immediately afterwards, check the runtime database and role from the cluster administrator's session. The expected result is `t` for an application connection to the dedicated member database. This query reports only that boolean.

```sh
runuser -u postgres -- psql -XAt -v ON_ERROR_STOP=1 \
    -h /run/heroeswatch-members-db -p 55439 -d postgres -c \
    "SELECT EXISTS (SELECT 1 FROM pg_stat_activity
                    WHERE datname = 'heroeswatch_members' AND usename = 'heroeswatch_members_app');"
```

To roll back a service-policy change, restore the recorded startup settings, provider drop-in and unit enablement, then reload systemd. If the website was previously serving, start the named cluster and website and repeat the socket, public profile and runtime role checks. Database cutover and data rollback follow the procedures below.

## Cut over with writes paused

1. Get approval for the maintenance window and this cutover. Confirm schema and grants on the member PostgreSQL instance. Confirm the tested application revision and retain the release that runs SQLite. Protect the rollback location before starting. Make no DNS or catalog changes for the website database.
2. Record pre-cutover invariants in a private operator session. For both `RusMermaid` and `Dj` check one owned canonical public URL, the stable member ID, the provider and subject bindings, stored status and linked forum consent/reading. Confirm the numeric founder badge identity remains bound to RusMermaid and the member status matches each approved account. Report pass/fail or counts without printing emails or provider subjects. Also count all members, aliases, bindings, consent rows, reputation readings and ledger events, even if more accounts have joined.
3. Enable maintenance for the **website only** at its reverse proxy. Stop the website service, reputation refresh worker, security notification dispatcher, and any scheduled or operator member writes. Let in-flight mail submissions finish before stopping if possible. Verify that all member writers are stopped. Leave readers and services for the VPN and game catalog independent. There is one active member database at a time.
4. In a restricted backup directory, use SQLite's backup API or the `sqlite3` shell `.backup` command for a consistent database snapshot. Keep the complete Data Protection key ring, the protected handoff directory when present, and the current release and configuration with restricted permissions. Allow the five-minute sign-in handoff window to drain before switching or restoring an older binary. Do not use a file-only copy of a database that may have uncheckpointed WAL. Run `PRAGMA quick_check` and `PRAGMA foreign_key_check` on the snapshot. Keep the original SQLite store in place and verify a restoration in a separate protected directory.
5. With the website still stopped, import the snapshot into a freshly provisioned version 2 target and verify equivalence. Use the absolute paths to the protected snapshot and migrator connection file. The utility opens SQLite read-only and checks its exact table manifest. A version 4 source preserves all twelve original tables, including duplicate email issuance rows. Historical requester keys are null, their admission tier is zero, and historical readings have `authenticated_source=0`. The upgrade records a publication withdrawal only for a claimed forum member who already had an explicit empty follow decision. Other publication preferences, sessions, pending notices and daily provider-budget counters start empty. Direct v4 transfer and in-place schema upgrade apply those same rules. A version 5 source copies and compares all sixteen tables, including revocations, grants, undelivered notices and count-only five-minute budget buckets. Daily counters have no email address or requester identifier. When setting a provider budget for the first rolling day, account separately for submissions the provider accepted before v4 cutover. Re-running either import accepts an empty or already equivalent target. Stop on a conflict and investigate before opening the site.

   ```sh
   dotnet run --project src/web/tools/MemberMigration -- import \
       --sqlite "$member_snapshot" --postgres-file "$member_migrator_connection_file" \
       --check-member RusMermaid=Founder --check-member Dj=Founder
   dotnet run --project src/web/tools/MemberMigration -- verify \
       --sqlite "$member_snapshot" --postgres-file "$member_migrator_connection_file" \
       --check-member RusMermaid=Founder --check-member Dj=Founder
   ```

6. Repeat the account identity checks from step 2 on PostgreSQL without logging sensitive values. The complete transfer comparison covers both named members, other rows, raw/red-star counts, aliases, stored display statuses and all legacy award data. Do not infer a verified forum identity from a public nickname. Preserve the public paths `/u/hero/RusMermaid` and `/u/hero/Dj`.
7. Complete read-only operator checks first. Record the PostgreSQL write boundary before starting the new website. The notification worker can claim and deliver pending messages immediately, even with all public traffic in maintenance. Apply the verified service drop-in, start the website, confirm health on loopback, and check both public URLs, private-account authorization and reputation/status results. Use post-write rollback once the application has started.
8. Open the website to visitors only after the checks pass. With consent, confirm actual account access for RusMermaid and Dj through the normal sign-in paths and check signed-out and cross-account privacy. Make and restore-test a protected PostgreSQL backup before retiring any source copies according to the operator's retention policy.

## Protection and recovery

Keep backups readable only by the designated operator. Encrypt any separately approved off-host copy and keep the recovery key separately. Rehearse recovery into a second isolated cluster with the same logical member database and versioned schema. Use a custom data dump of the two member schemas and leave the destination's version marker to schema provisioning. Set `PGHOST`, `PGPORT`, `PGDATABASE`, `PGUSER` and `PGPASSFILE` for the source cluster before running `pg_dump`. Use the isolated restore instance's socket, port and own passfile for `pg_restore`. Confirm both endpoints in the private operator session.

```sh
umask 077
pg_dump --format=custom --data-only \
    --schema=member_private --schema=member_public \
    --exclude-table=member_private.schema_version \
    --file="$member_backup"

# Run after bootstrapping a fresh isolated recovery instance.
PGPASSFILE="$member_restore_passfile" pg_restore \
    --host="$member_restore_socket" --port="$member_restore_port" \
    --username=heroeswatch_members_migrator --single-transaction --no-owner --no-privileges \
    --data-only --dbname=heroeswatch_members "$member_backup"
```

Before activating a restored target, run `MemberMigration check-schema` to validate its structure. At cutover, run the `MemberMigration verify` command above against the frozen source to verify both structural and row-level equivalence, including the required identity, binding and alias checks. Confirm the application role can use the data through the intended grants. Verify that the restored roster identity sequence accepts a new synthetic row and that a reserved old handle still cannot be reassigned. Rehearse restoring the Data Protection key ring separately without exposing it.

**Rollback before starting PostgreSQL member writers.** Keep maintenance on, stop the website and disable the PostgreSQL drop-in. Use the temporary emergency provider configuration below with the tested, revocation-aware application and the preserved private keys. For a version 4 source, stage a protected SQLite backup in a fresh account directory and let this application apply the additive version 5 migration there. Keep the original source for recovery. Recheck health, both public links and the expected active backend before releasing maintenance.

**Rollback after PostgreSQL accepts writes.** Keep maintenance on and stop all PostgreSQL member writers, including the notification dispatcher. Take a fresh protected PostgreSQL backup. Export to a new path, never over the former SQLite source, and verify equivalence while writes are paused. The export is always SQLite version 5, with the full session registry and pending delivery state. Use the same tested, revocation-aware release with the emergency provider configuration after verifying the export.

```sh
dotnet run --project src/web/tools/MemberMigration -- export \
    --sqlite "$fresh_rollback_sqlite" --postgres-file "$member_migrator_connection_file" \
    --check-member RusMermaid=Founder --check-member Dj=Founder
dotnet run --project src/web/tools/MemberMigration -- verify \
    --sqlite "$fresh_rollback_sqlite" --postgres-file "$member_migrator_connection_file" \
    --check-member RusMermaid=Founder --check-member Dj=Founder
```

Run SQLite integrity and foreign-key checks on the export. Preserve the prior SQLite database, WAL and shared memory files as a set. Stage the replacement database in a new protected account directory with the correct ownership, permissions, and a validated copy of the existing key ring and private handoff state. With the service stopped, replace the PostgreSQL-specific provider drop-in with the temporary rollback drop-in below. Its directory must already contain the verified `accounts.sqlite3` checkpoint. The service opens that file in read/write mode and checks for a version 4 or 5 member store before enabling writes. Reload systemd, start the same compatible release and verify the account and URL checks before reopening. If the reverse export or verification fails, keep PostgreSQL as the authoritative copy and hold the maintenance window while repairing it. Never resume writes to the old pre-cutover SQLite data after new PostgreSQL writes.


Point the temporary emergency rollback drop-in at the prepared private recovery directory.

```ini
[Service]
Environment=Accounts__Provider=SQLiteEmergencyRollback
Environment=Accounts__DataDirectory=/var/lib/heroeswatch/verified-rollback/accounts
UnsetEnvironment=Accounts__PostgreSqlConnectionFile
```

Remove the emergency drop-in when the next verified PostgreSQL cutover installs the normal provider settings. With this release, a missing provider or a plain `SQLite` selector stops the Production website at startup.
