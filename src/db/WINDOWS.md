# Windows handoff

The HeroesWatch database is portable. Do not copy a macOS PostgreSQL data
directory to Windows. Transfer either of these checked-in files:

- `HeroesWatch.sql` — plain PostgreSQL SQL; the most universal option.
- `HeroesWatch.backup` — historical initial schema, PostgreSQL custom format.

The current SQL creates 176 tables, 1,309 fields, 159 ENUM types and 452 foreign
keys. The backup contains the original 173-table contract and requires
`postgres/migrations/0002_relationship_integrity.sql` followed by
the remaining migrations 0003 through 0008 in order.
Neither contains game rows.

## Free software

Use the free editions of:

- PostgreSQL: https://www.postgresql.org/download/windows/
- DBeaver Community: https://dbeaver.io/download/

DBeaver Community is open source and is not DBeaver PRO or a trial.

## Option A: open the SQL file

1. Install PostgreSQL and DBeaver Community.
2. Create an empty PostgreSQL database named `HeroesWatch`.
3. In DBeaver, create a PostgreSQL connection to:
   - Host: `localhost`
   - Port: `5432`
   - Database: `HeroesWatch`
   - Username/password: the values selected during PostgreSQL installation.
4. Open `HeroesWatch.sql` in DBeaver's SQL Editor.
5. Execute the entire script once.
6. Refresh `Schemas → heroes_watch → Tables`.

Expected result: DBeaver displays 176 tables under the `heroes_watch` schema.

## Option B: restore the backup

1. Create an empty database named `HeroesWatch` owned by the local catalog role.
2. In PowerShell, change to the directory containing `HeroesWatch.backup`. Use
   PostgreSQL's `pg_restore` (add the PostgreSQL `bin` directory to `PATH` or
   use the executable's full path) and replace `catalog_owner` with the database
   owner's username. Enter the password when prompted.

   ```powershell
   pg_restore --host=localhost --port=5432 --username=catalog_owner --dbname=HeroesWatch --no-owner --no-privileges --single-transaction "HeroesWatch.backup"
   ```

3. Continue only after `pg_restore` exits successfully. Each object belongs
   to the restoring role and archive grants are skipped. Any restore error
   rolls back the archive restore as a whole.
4. In DBeaver, refresh `Schemas → heroes_watch → Tables` and continue with the
   migration scripts below. Each script manages its own transaction.
5. Execute `postgres/migrations/0002_relationship_integrity.sql` once.
6. Execute `postgres/migrations/0003_nullable_identity_and_campaign_scope.sql`
   once. A campaign hero may omit a starting scenario. A specified scenario
   must belong to that campaign.
7. Execute `postgres/migrations/0004_creature_tier_terminology.sql`, then
   `postgres/migrations/0005_creature_numeric_speed.sql`, once each.
8. Execute `postgres/migrations/0006_catalog_guards.sql` once. It validates
   existing rows and rolls back on invalid costs, links or cycles.
9. Execute `postgres/migrations/0007_source_detail_profiles.sql` once for
    exceptional creature profiles and nullable source-unknown flags.
10. Execute `postgres/migrations/0008_fractional_magic_defense.sql` once.
    On the 45,560-row catalog, run `data/h67-profile-enrichment.sql` before the
    current research import; see the October 14 follow-up resolution record.
11. Before importing into an existing catalog, execute
   `data/creature-tier-corrections.sql`; then use the current full catalog.

The backup is a PostgreSQL schema-only custom archive. A previous restore into
an empty PostgreSQL 18.6 database passed the same verification checks as the
plain SQL file.

## Verification

After either method, open `postgres/verify.sql` and execute it. It must report:

```text
tables       176
columns      1309
foreign_keys 452
```

The original diagram SHA-256 reported by the verifier remains:

```text
b04dd68ee09f7a1f86c055a2e3d01c690daf2791343ad7ca33bc637c59a58673
```

The current contract additionally includes reviewed overlay version 8; the
unchanged diagram hash alone does not describe those added constraints.

The initial SQL is intentionally clean-install only. Run it once in an empty
database; it will fail safely instead of overwriting an existing
`heroes_watch` schema.
