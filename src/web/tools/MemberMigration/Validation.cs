using System.Data.Common;
using System.Globalization;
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

    internal static void CheckSqlite(SqliteConnection db, SqliteTransaction tx)
    {
        if (Count(db, tx, "PRAGMA main.user_version") != 4)
            throw new MigrationException("Expected SQLite member schema v4. Rehearse any source upgrade on a protected copy.");
        var tables = Names(db, tx, "SELECT name FROM main.sqlite_schema WHERE type='table' AND name NOT GLOB 'sqlite_*'");
        if (!tables.SetEquals(MemberTables.All.Select(t => t.Name)))
            throw new MigrationException("SQLite tables differ from the supported member schema.");
        foreach (var table in MemberTables.All)
        {
            var columns = Names(db, tx, $"SELECT name FROM pragma_table_xinfo('{table.Name}')");
            if (!columns.SetEquals(table.Columns.Where(c => c.SqliteName != "rowid").Select(c => c.SqliteName ?? c.Name)))
                throw new MigrationException($"SQLite columns differ in {table.Name}.");
        }

        using var integrity = Command(db, tx, "PRAGMA main.integrity_check");
        if (!Equals(integrity.ExecuteScalar(), "ok"))
            throw new MigrationException("SQLite integrity_check failed.");
        using var references = Command(db, tx, "PRAGMA main.foreign_key_check");
        using var reader = references.ExecuteReader();
        if (reader.Read())
            throw new MigrationException("SQLite foreign_key_check found an invalid relationship.");
    }

    internal static void CheckPostgres(NpgsqlConnection db, NpgsqlTransaction tx)
    {
        using (var identity = Command(db, tx, """
            SELECT current_database() = 'heroeswatch_members'
                AND current_user = 'heroeswatch_members_migrator'
                AND session_user = current_user
                AND EXISTS (SELECT 1 FROM pg_roles WHERE rolname=current_user AND NOT
                    (rolsuper OR rolcreatedb OR rolcreaterole OR rolreplication OR rolbypassrls))
                AND current_setting('session_replication_role') = 'origin'
                AND current_setting('server_version_num')::integer >= 160000
            """))
        {
            if (!Equals(identity.ExecuteScalar(), true))
                throw new MigrationException("Connected database, role or server settings do not match the member database.");
        }
        using (var gate = Command(db, tx, "SET LOCAL lock_timeout = '15s'; SELECT pg_advisory_xact_lock(1213683533, 1)"))
            gate.ExecuteNonQuery();

        // Block direct DML as well as cooperative application transactions for the entire copy and comparison.
        var tableNames = string.Join(", ", MemberTables.All.Select(t => t.Identifier(true)));
        using (var locks = Command(db, tx, $"LOCK TABLE member_private.schema_version, {tableNames} IN SHARE ROW EXCLUSIVE MODE"))
            locks.ExecuteNonQuery();

        if (Count(db, tx, "SELECT count(*) FROM member_private.schema_version") != 1 ||
            Count(db, tx, "SELECT count(*) FROM member_private.schema_version WHERE version=1") != 1)
            throw new MigrationException("Expected version 1 of the PostgreSQL member schema.");
        var tables = Names(db, tx, """
            SELECT table_schema || '.' || table_name FROM information_schema.tables
            WHERE table_schema IN ('member_private','member_public') AND table_type='BASE TABLE'
            """);
        if (!tables.SetEquals(MemberTables.All.Select(t => t.Identifier(true)).Append("member_private.schema_version")))
            throw new MigrationException("PostgreSQL tables differ from the supported member schema.");
        foreach (var table in MemberTables.All)
        {
            var columns = Names(db, tx, $"""
                SELECT column_name FROM information_schema.columns
                WHERE table_schema='{table.Schema}' AND table_name='{table.Name}'
                """);
            if (!columns.SetEquals(table.Columns.Select(c => c.Name)))
                throw new MigrationException($"PostgreSQL columns differ in {table.Name}.");
        }
    }

    internal static void CheckProfiles(DbConnection db, DbTransaction tx)
    {
        var priv = db is NpgsqlConnection ? "member_private." : "main.";
        var pub = db is NpgsqlConnection ? "member_public." : "main.";
        // Stable addresses have two application-level relationships in addition to their database foreign keys.
        if (Count(db, tx, $"""
            SELECT count(*) FROM {priv}members m
            WHERE NOT EXISTS (SELECT 1 FROM {pub}member_public_profiles p WHERE p.member_id=m.id)
            """) != 0 || Count(db, tx, $"""
            SELECT count(*) FROM {pub}member_public_profiles p
            WHERE NOT EXISTS (SELECT 1 FROM {pub}member_public_handles h WHERE h.member_id=p.member_id AND h.handle=p.canonical_handle)
               OR NOT EXISTS (SELECT 1 FROM {pub}member_public_handles h WHERE h.member_id=p.member_id AND h.handle=p.fallback_handle)
            """) != 0)
            throw new MigrationException("A public profile or a required stable address is missing.");
    }

    internal static void CheckMembers(DbConnection left, DbTransaction leftTx, DbConnection right, DbTransaction rightTx,
        IReadOnlyList<MemberCheck> requested)
    {
        for (var index = 0; index < requested.Count; index++)
        {
            var expected = requested[index];
            var a = GetMember(left, leftTx, expected.Handle);
            var b = GetMember(right, rightTx, expected.Handle);
            if (a is null || b is null || a.Value.Id != b.Value.Id ||
                a.Value.Status != expected.Status || b.Value.Status != expected.Status ||
                !GetLogins(left, leftTx, a.Value.Id).SequenceEqual(GetLogins(right, rightTx, b.Value.Id)))
                throw new MigrationException($"Requested member checkpoint {index + 1} failed.");
        }
    }

    private static (string Id, string Status)? GetMember(DbConnection db, DbTransaction tx, string handle)
    {
        var priv = db is NpgsqlConnection ? "member_private." : "main.";
        var pub = db is NpgsqlConnection ? "member_public." : "main.";
        using var command = Command(db, tx, $"""
            SELECT p.member_id, COALESCE(s.status, 'Member') FROM {pub}member_public_profiles p
            JOIN {pub}member_public_handles a ON a.member_id=p.member_id AND a.handle=p.canonical_handle
            LEFT JOIN {priv}member_statuses s ON s.member_id=p.member_id
            WHERE p.canonical_handle=@value
            """);
        BindText(command, handle);
        using var reader = command.ExecuteReader();
        if (!reader.Read())
            return null;
        var result = (reader.GetString(0), reader.GetString(1));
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
