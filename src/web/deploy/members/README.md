# Website member database

SQLite remains the active production member store until an approved cutover. The PostgreSQL backend stores website accounts in `heroeswatch_members` on a dedicated instance. Use a separate service, data directory and socket from any game catalog instance. Never point the website or migration utility at the Heroes catalog.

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

Run the cluster under a dedicated OS account. Keep its data directory mode `0700`. Assign the socket directory to the cluster OS account and the dedicated group `heroeswatch-members-db`, with directory mode `2750`. Only the cluster OS account can replace the socket path. The website service and authorized migration operators connect through group permissions on the socket itself. Keep the cluster administrator connection separate from the application and migration connections. A minimal member `pg_hba.conf` can use `peer` for the local cluster administrator and `scram-sha-256` for the two service roles. Install the first line with your actual cluster administrator name and peer mapping.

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

Run schema setup using the restricted migration principal. Use the operator's mode-`0600` `PGPASSFILE`, or enter credentials at the prompt. The schema code uses a transaction and an advisory lock. Reapplying the same version checks the version marker and reasserts service grants. Unexpected versions or partial unregistered schemas fail.

```sh
psql -X -h /run/heroeswatch-members-db -p 55439 -d heroeswatch_members \
    -U heroeswatch_members_migrator -f src/web/deploy/members/001-schema.sql
```

- `heroeswatch_members_app` handles website reads and writes. It cannot create objects, change member statuses, issue legacy awards, or add entries to the approved Heroes Community roster.
- `heroeswatch_members_migrator` owns the two member schemas and can copy, maintain or restore member records and manage member-only approval data. It has no cluster administration or ownership of the database itself.
- `member_private` contains verified email addresses, opaque provider/subject links, hashed email challenges, roster, private shortcuts, cached reputation and the legacy points ledger. The display-only `member_statuses` table uses `Member`, `Founder`, `CoFounder` or `Moderator`. An absent status is `Member`. These values carry no application permissions.
- `member_public` holds public names and permanent URL aliases. Aliases remain reserved when the original account is removed. The website's anonymous DTO exposes the display fields and a forum link and reading from the verified roster only. The runtime role needs both schemas to authenticate accounts. There is no anonymous database login.

The [defensive review](SECURITY-REVIEW.md) describes the protections and the regression checks.

## Configure or rehearse the application

Keep each credential, SQLite snapshot and rollback directory in an operator- or root-owned path. The Unix checks use the system's `/usr/bin/id` and `/usr/bin/stat`. Custom macOS Allow ACLs require operator review before using the path.

Store the application's Npgsql connection string in a private file. The file contents have the form below. Supply the web role's real SCRAM password only in the protected file. Use the same credentials mechanism for the separate migration connection file, with the migration role's password. Do not share either file or its contents in a review artifact. The app does not perform PostgreSQL schema changes at startup.

```text
Host=/run/heroeswatch-members-db;Port=55439;Database=heroeswatch_members;Username=heroeswatch_members_app;Password=<private SCRAM password>
```

On systemd, keep the source file root-owned and mode `0600`. Use a service drop-in under the member website's unit so only that service can read the credential. For the sample socket group, the drop-in contains the following. Enable it only at the cutover.

```ini
[Service]
SupplementaryGroups=heroeswatch-members-db
LoadCredential=members-app.connection:/etc/heroeswatch/members-app.connection
Environment=Accounts__Provider=PostgreSQL
Environment=Accounts__PostgreSqlConnectionFile=%d/members-app.connection
```

Keep `Accounts__DataDirectory` pointed at the existing private account directory. It holds the ASP.NET Data Protection key ring under `keys/` and encrypted, short-lived sign-in handoffs under `handoffs/`. Keep the existing Google client, Resend setup and founder badge identity configuration. The PostgreSQL connection contains no Google or email-relay credentials. Provider links preserve the provider and stable subject. Neither Google passwords nor OAuth tokens are stored in the member database.

Rehearse with a separate PostgreSQL cluster or an isolated database environment built exclusively for synthetic members. Use the same versioned SQL and account application with an isolated Data Protection key ring, private credentials, and loopback web and mail endpoints. Exercise the account flow, including code expiry, wrong-code limits, provider subject continuity, trusted email proof, duplicate rejection, public aliases and owner-only access. Use approved test identities for an interactive Google end-to-end check. Application fixtures test claim/linking behavior locally and do not prove a third-party Google exchange.

The [rehearsal workflow](../../../../.github/workflows/member-database.yml) builds the website and transfer tool, creates an isolated cluster, exercises sign-in and compares the rollback database. An empty, stopped staging instance is also available on the VPS at `/srv/heroeswatch/staging/member-postgres`. Its local `cluster` wrapper supports `start`, `status`, `psql app`, `psql migrator`, and `stop`. Use synthetic data for staging rehearsals.

## Cut over with writes paused

1. Get approval for the maintenance window and this cutover. Confirm schema and grants on the member PostgreSQL instance. Confirm the tested application revision and retain the release that runs SQLite. Protect the rollback location before starting. Make no DNS or catalog changes for the website database.
2. Record pre-cutover invariants in a private operator session. For both `RusMermaid` and `Dj` check one owned canonical public URL, the stable member ID, the provider and subject bindings, stored status and linked forum consent/reading. Confirm the numeric founder badge identity remains bound to RusMermaid and the member status matches each approved account. Report pass/fail or counts without printing emails or provider subjects. Also count all members, aliases, bindings, consent rows, reputation readings and ledger events, even if more accounts have joined.
3. Enable maintenance for the **website only** at its reverse proxy. Stop the website service, its reputation refresh worker and any scheduled or operator member writes. Verify the service is stopped and no other writer is touching the SQLite store. Leave readers and services for the VPN and game catalog independent. There is one active member database at a time.
4. In a restricted backup directory, use SQLite's backup API or the `sqlite3` shell `.backup` command for a consistent database snapshot. Keep the complete Data Protection key ring and the current release and configuration with restricted permissions. Allow the five-minute sign-in handoff window to drain before switching or restoring an older binary. Do not use a file-only copy of a database that may have uncheckpointed WAL. Run `PRAGMA quick_check` and `PRAGMA foreign_key_check` on the snapshot. Keep the original SQLite store in place and verify a restoration in a separate protected directory.
5. With the website still stopped, import the snapshot into a freshly provisioned target and verify complete equivalence. Use the absolute paths to the protected snapshot and migrator connection file. The transfer program will accept retries only for an empty or already equivalent target. Stop on a conflict and investigate the report before opening the site.

   ```sh
   dotnet run --project src/web/tools/MemberMigration -- import \
       --sqlite "$member_snapshot" --postgres-file "$member_migrator_connection_file" \
       --check-member RusMermaid=Founder --check-member Dj=Founder
   dotnet run --project src/web/tools/MemberMigration -- verify \
       --sqlite "$member_snapshot" --postgres-file "$member_migrator_connection_file" \
       --check-member RusMermaid=Founder --check-member Dj=Founder
   ```

6. Repeat the account identity checks from step 2 on PostgreSQL without logging sensitive values. The complete transfer comparison covers both named members, other rows, raw/red-star counts, aliases, stored display statuses and all legacy award data. Do not infer a verified forum identity from a public nickname. Preserve the public paths `/u/hero/RusMermaid` and `/u/hero/Dj`.
7. Apply the verified service drop-in and start the website while external traffic remains in maintenance. Confirm health on loopback and check both public URLs, signs of correct private-account authorization and matching reputation/status results. Restrict checks before the write boundary to read-only activity. Authenticated requests and the reputation worker may write. Use the synthetic rehearsal for those flows in advance. If you sign in or load account settings after switching the running service, follow the post-write rollback path.
8. Open the website to visitors only after the checks pass. Record when PostgreSQL became the active writer. With consent, confirm actual account access for RusMermaid and Dj through the normal sign-in paths and check signed-out and cross-account privacy. Make and restore-test a protected PostgreSQL backup before retiring any source copies according to the operator's retention policy.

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

After restore, compare row counts and the required identity/binding/alias checks. Confirm the application role can use the data through the intended grants. Verify that the restored roster identity sequence accepts a new synthetic row and that a reserved old handle still cannot be reassigned. Rehearse restoring the Data Protection key ring separately without exposing it.

**Rollback before PostgreSQL accepts writes.** Keep maintenance on, stop the website, disable the PostgreSQL drop-in, and restart the last tested SQLite release with its original private account directory. Recheck health, both public links and the expected active backend before releasing maintenance.

**Rollback after PostgreSQL accepts writes.** Keep maintenance on and stop all PostgreSQL member writers. Take a fresh protected PostgreSQL backup. Export to a new path, never over the former SQLite source, and verify equivalence while writes are paused.

```sh
dotnet run --project src/web/tools/MemberMigration -- export \
    --sqlite "$fresh_rollback_sqlite" --postgres-file "$member_migrator_connection_file" \
    --check-member RusMermaid=Founder --check-member Dj=Founder
dotnet run --project src/web/tools/MemberMigration -- verify \
    --sqlite "$fresh_rollback_sqlite" --postgres-file "$member_migrator_connection_file" \
    --check-member RusMermaid=Founder --check-member Dj=Founder
```

Run SQLite integrity and foreign-key checks on the export. Preserve the prior SQLite database, WAL and shared memory files as a set. Stage the replacement database in a new protected account directory with the correct ownership, permissions, and a validated copy of the existing key ring and private handoff state. Select the rollback directory with `Accounts__DataDirectory` while the service is stopped. Use a SQLite-capable application version that understands the exported schema. Verify the account and URL checks again before reopening. If the reverse export or verification fails, keep PostgreSQL as the authoritative copy and hold the maintenance window while repairing it. Never resume writes to the old pre-cutover SQLite data after new PostgreSQL writes.
