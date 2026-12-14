# PostgreSQL schema contract

`postgres-v2.manifest` records a SHA-256 digest for each table in the v2 member schema through migration 003. Its compatibility marker remains 2. The digest for the private forum cache includes the pause flag, its default and both check constraints. The catalog query reads logical column definitions, key and check constraints, foreign-key actions and trigger modes, index keys, predicates and operator classes, and identity sequence settings. Index and constraint names can change without changing these digests. Sequence values advance with use and are checked separately during transfer.

Generate a reference on a **fresh disposable database** after applying the reviewed bootstrap and migrations 001, 002 and 003. Set the regular libpq connection variables for its restricted migrator, then run this from the repository root:

```sh
PGCLIENTENCODING=UTF8 PGOPTIONS='-c search_path=pg_catalog' psql -XAtq -F '|' -v ON_ERROR_STOP=1 \
  -f src/web/tools/MemberMigration/Schema/postgres-v2.sql > "$private_work/generated-v2.manifest"
diff -u src/web/tools/MemberMigration/Schema/postgres-v2.manifest "$private_work/generated-v2.manifest"
```

Review reference changes together with their DDL. Run the fixture against each supported server major before accepting a new reference, since PostgreSQL renders check and index expressions from its own parser. The migration binary embeds the catalog query and the reviewed digests. Its `check-schema`, `check-legacy-rollback`, `import`, `verify` and `export` operations perform the same structural check under table locks.
