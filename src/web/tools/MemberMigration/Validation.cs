using System.Data.Common;
using System.Globalization;
using HeroesWatch.Web.Accounts;
using Microsoft.Data.Sqlite;
using Npgsql;

namespace HeroesWatch.MemberMigration;

internal static class Validation
{
    internal static DbCommand Command(DbConnection db, DbTransaction tx, string sql)
    {
        var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = sql;
        return command;
    }

    internal static long Count(DbConnection db, DbTransaction tx, string sql)
    {
        using var command = Command(db, tx, sql);
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    private static HashSet<string> Names(DbConnection db, DbTransaction tx, string sql)
    {
        using var command = Command(db, tx, sql);
        using var reader = command.ExecuteReader();
        var names = new HashSet<string>(StringComparer.Ordinal);
        while (reader.Read())
            names.Add(reader.GetString(0));
        return names;
    }

    internal static int CheckSqlite(SqliteConnection db, SqliteTransaction tx)
    {
        var version = Count(db, tx, "PRAGMA main.user_version");
        if (version is not (4 or 5 or 6))
            throw new MigrationException("Expected SQLite member schema v4, v5 or v6. Rehearse any source upgrade on a protected copy.");
        var expected = MemberTables.ForSqliteVersion((int)version);
        var tables = Names(db, tx, "SELECT name FROM main.sqlite_schema WHERE type='table' AND name NOT GLOB 'sqlite_*'");
        if (!tables.SetEquals(expected.Select(t => t.Name)))
            throw new MigrationException("SQLite tables differ from the supported member schema.");
        foreach (var table in expected)
        {
            var columns = Names(db, tx, $"SELECT name FROM pragma_table_xinfo('{table.Name}')");
            var physicalColumns = table.Columns.Where(c => c.SqliteName != "rowid" && version >= c.FirstSqliteVersion);
            if (!columns.SetEquals(physicalColumns.Select(c => c.SqliteName ?? c.Name)))
                throw new MigrationException($"SQLite columns differ in {table.Name}.");
        }

        using var integrity = Command(db, tx, "PRAGMA main.integrity_check");
        if (!Equals(integrity.ExecuteScalar(), "ok"))
            throw new MigrationException("SQLite integrity_check failed.");
        using var references = Command(db, tx, "PRAGMA main.foreign_key_check");
        using var reader = references.ExecuteReader();
        if (reader.Read())
            throw new MigrationException("SQLite foreign_key_check found an invalid relationship.");
        return (int)version;
    }

    internal static void CheckPostgres(NpgsqlConnection db, NpgsqlTransaction tx)
    {
        // An unexpected policy must produce an error instead of silently hiding source or target rows.
        using (var policy = Command(db, tx, "SET LOCAL search_path = pg_catalog; SET LOCAL row_security = off; SET LOCAL lock_timeout = '15s'"))
            policy.ExecuteNonQuery();
        using (var identity = Command(db, tx, """
            SELECT current_database() = 'heroeswatch_members'
                AND current_user = 'heroeswatch_members_migrator'
                AND session_user = current_user
                AND EXISTS (
                    SELECT 1 FROM pg_roles r WHERE r.rolname=current_user AND r.rolcanlogin
                    AND NOT (r.rolsuper OR r.rolcreatedb OR r.rolcreaterole OR r.rolreplication
                        OR r.rolbypassrls OR r.rolinherit)
                    AND NOT EXISTS (SELECT 1 FROM pg_auth_members m WHERE m.member=r.oid))
                AND EXISTS (
                    SELECT 1 FROM pg_database d JOIN pg_roles o ON o.oid=d.datdba
                    WHERE d.datname=current_database() AND o.rolname='heroeswatch_members_owner' AND NOT o.rolcanlogin
                      AND pg_encoding_to_char(d.encoding)='UTF8' AND d.datlocprovider='c'
                      AND d.datcollate='C' AND d.datctype='C')
                AND NOT has_database_privilege(current_user, current_database(), 'CREATE')
                AND NOT has_database_privilege(current_user, current_database(), 'TEMPORARY')
                AND (SELECT count(*) FROM pg_namespace n JOIN pg_roles r ON r.oid=n.nspowner
                     WHERE n.nspname IN ('member_private','member_public') AND r.rolname=current_user) = 2
                AND NOT EXISTS (SELECT 1 FROM pg_namespace n WHERE n.nspname NOT IN ('member_private','member_public')
                    AND has_schema_privilege(current_user, n.oid, 'CREATE'))
                AND current_setting('session_replication_role') = 'origin'
                AND current_setting('server_version_num')::integer >= 160000
            """))
        {
            if (!Equals(identity.ExecuteScalar(), true))
                throw new MigrationException("Connected database, role or server settings do not match the member database.");
        }
        using (var gate = Command(db, tx, "SELECT pg_advisory_xact_lock(1213683533, 1)"))
            gate.ExecuteNonQuery();

        // Block direct DML as well as cooperative application transactions for the entire copy and comparison.
        var tableNames = string.Join(", ", MemberTables.All.Select(t => t.Identifier(true)));
        using (var locks = Command(db, tx, $"LOCK TABLE member_private.schema_version, {tableNames} IN SHARE ROW EXCLUSIVE MODE"))
            locks.ExecuteNonQuery();

        // Inspect the catalog under the table locks, before even the version marker is read.
        var tables = new HashSet<string>(StringComparer.Ordinal);
        using (var manifest = Command(db, tx, """
            SELECT n.nspname || '.' || c.relname,
                   c.relkind='r' AND r.rolname=current_user AND NOT (c.relrowsecurity OR c.relforcerowsecurity)
                   AND NOT EXISTS (SELECT 1 FROM pg_inherits i WHERE i.inhparent=c.oid OR i.inhrelid=c.oid)
            FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace JOIN pg_roles r ON r.oid=c.relowner
            WHERE n.nspname IN ('member_private','member_public') AND c.relkind IN ('r','p','f')
            """))
        using (var rows = manifest.ExecuteReader())
        {
            while (rows.Read())
            {
                if (!rows.GetBoolean(1))
                    throw new MigrationException("PostgreSQL member table ownership, type or row security differs from the supported schema.");
                tables.Add(rows.GetString(0));
            }
        }
        if (!tables.SetEquals(MemberTables.All.Select(t => t.Identifier(true)).Append("member_private.schema_version")))
            throw new MigrationException("PostgreSQL tables differ from the supported member schema.");
        if (Count(db, tx, "SELECT count(*) FROM member_private.schema_version") != 1 ||
            Count(db, tx, "SELECT count(*) FROM member_private.schema_version WHERE version=2") != 1)
            throw new MigrationException("Expected version 2 of the PostgreSQL member schema.");
        PostgresSchemaContract.Check(db, tx);
    }

    internal static void CheckProfiles(DbConnection db, DbTransaction tx)
    {
        var priv = db is NpgsqlConnection ? "member_private." : "main.";
        var pub = db is NpgsqlConnection ? "member_public." : "main.";
        var expectedMembers = Count(db, tx, $"SELECT count(*) FROM {priv}members");
        if (Count(db, tx, $"SELECT count(*) FROM {pub}member_public_profiles") != expectedMembers ||
            Count(db, tx, $"""
                SELECT count(*) FROM (SELECT handle_key FROM {pub}member_public_handles
                GROUP BY handle_key HAVING count(*) > 1) AS duplicate_keys
                """) != 0)
            throw InvalidPublicAddress();

        // Stream all aliases, including tombstones. Keep only the current member's two required route keys.
        using var routes = Command(db, tx, $"""
            SELECT h.handle, h.handle_key, h.member_id, p.canonical_handle, p.fallback_handle, m.id
            FROM {pub}member_public_handles h
            LEFT JOIN {pub}member_public_profiles p ON p.member_id=h.member_id
            LEFT JOIN {priv}members m ON m.id=h.member_id
            ORDER BY h.member_id
            """);
        using var rows = routes.ExecuteReader();
        long membersWithRoutes = 0;
        string? member = null, canonicalKey = null, fallbackKey = null;
        bool hasCanonical = true, hasFallback = true;
        while (rows.Read())
        {
            var key = rows.GetString(1);
            if (!string.Equals(AccountStore.PublicHandleKey(rows.GetString(0)), key, StringComparison.Ordinal))
                throw InvalidPublicAddress();
            if (rows.IsDBNull(2))
                continue; // A reserved tombstone has a valid lookup key and no owner.

            var owner = rows.GetString(2);
            if (owner != member)
            {
                if (!hasCanonical || !hasFallback || rows.IsDBNull(3) || rows.IsDBNull(4) || rows.IsDBNull(5))
                    throw InvalidPublicAddress();
                member = owner;
                canonicalKey = AccountStore.PublicHandleKey(rows.GetString(3));
                fallbackKey = AccountStore.PublicHandleKey(rows.GetString(4));
                hasCanonical = false;
                hasFallback = false;
                membersWithRoutes++;
            }
            hasCanonical |= key == canonicalKey;
            hasFallback |= key == fallbackKey;
        }
        if (!hasCanonical || !hasFallback || membersWithRoutes != expectedMembers)
            throw InvalidPublicAddress();
    }

    private static MigrationException InvalidPublicAddress() =>
        new("A public profile, reserved address or required route lookup is inconsistent.");

    internal static void CheckMembers(DbConnection left, DbTransaction leftTx, DbConnection right, DbTransaction rightTx,
        IReadOnlyList<MemberCheck> requested)
    {
        for (var index = 0; index < requested.Count; index++)
        {
            var expected = requested[index];
            var a = GetMember(left, leftTx, expected.Handle);
            var b = GetMember(right, rightTx, expected.Handle);
            if (a is null || b is null || a.Value.Id != b.Value.Id || a.Value.Canonical != b.Value.Canonical ||
                a.Value.Status != expected.Status || b.Value.Status != expected.Status ||
                !GetLogins(left, leftTx, a.Value.Id).SequenceEqual(GetLogins(right, rightTx, b.Value.Id)))
                throw new MigrationException($"Requested member checkpoint {index + 1} failed.");
        }
    }

    private static (string Id, string Canonical, string Status)? GetMember(DbConnection db, DbTransaction tx, string handle)
    {
        var key = AccountStore.PublicHandleKey(handle);
        if (key is null)
            return null;
        var priv = db is NpgsqlConnection ? "member_private." : "main.";
        var pub = db is NpgsqlConnection ? "member_public." : "main.";
        using var command = Command(db, tx, $"""
            SELECT p.member_id, p.canonical_handle, COALESCE(s.status, 'Member') FROM {pub}member_public_handles a
            JOIN {pub}member_public_profiles p ON p.member_id=a.member_id
            LEFT JOIN {priv}member_statuses s ON s.member_id=p.member_id
            WHERE a.handle_key=@value
            """);
        BindText(command, key);
        using var reader = command.ExecuteReader();
        if (!reader.Read() || AccountStore.PublicHandleKey(reader.GetString(1)) != key)
            return null;
        var result = (reader.GetString(0), reader.GetString(1), reader.GetString(2));
        return reader.Read() ? null : result;
    }

    private static (string Provider, string Subject)[] GetLogins(DbConnection db, DbTransaction tx, string id)
    {
        var table = db is NpgsqlConnection ? "member_private.external_logins" : "main.external_logins";
        using var command = Command(db, tx, $"SELECT provider,subject FROM {table} WHERE member_id=@value");
        BindText(command, id);
        using var reader = command.ExecuteReader();
        var logins = new List<(string Provider, string Subject)>();
        while (reader.Read())
            logins.Add((reader.GetString(0), reader.GetString(1)));
        return logins.OrderBy(pair => pair.Provider, StringComparer.Ordinal)
            .ThenBy(pair => pair.Subject, StringComparer.Ordinal).ToArray();
    }

    private static void BindText(DbCommand command, string value)
    {
        var bind = command.CreateParameter();
        bind.ParameterName = "value";
        bind.DbType = System.Data.DbType.String;
        bind.Value = value;
        command.Parameters.Add(bind);
    }
}
