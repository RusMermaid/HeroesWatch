using System.Data;
using System.Data.Common;
using System.Globalization;
using Microsoft.Data.Sqlite;
using Npgsql;

namespace HeroesWatch.Web.Accounts;

public sealed partial class AccountStore
{
    private const string PostgresDatabase = "heroeswatch_members";
    private const string RuntimeRole = "heroeswatch_members_app";
    private const string MigrationRole = "heroeswatch_members_migrator";
    private readonly string? postgresConnectionString;
    private readonly bool operatorCommand;

    private AccountStore(string directory, TimeProvider? clock, string? founderMemberId, string postgres,
        bool operatorCommand, int? dailyEmailCodeLimit)
        : this(directory, clock, founderMemberId, dailyEmailCodeLimit)
    {
        postgresConnectionString = postgres;
        this.operatorCommand = operatorCommand;
    }

    internal static AccountStore FromConfiguration(string directory, IConfiguration settings,
        IWebHostEnvironment environment, bool operatorCommand)
    {
        var provider = settings["Accounts:Provider"];
        var file = settings["Accounts:PostgreSqlConnectionFile"];
        var founder = settings["Reputation:FounderMemberId"];
        var dailyEmailCodeLimit = ParseDailyEmailCodeLimit(settings["Accounts:Mail:DailyCodeLimit"]);
        var rollback = string.Equals(provider, "SQLiteEmergencyRollback", StringComparison.OrdinalIgnoreCase);

        if (rollback || string.IsNullOrWhiteSpace(provider) || provider.Equals("SQLite", StringComparison.OrdinalIgnoreCase))
        {
            if (!string.IsNullOrWhiteSpace(file))
                throw new InvalidOperationException("Select the PostgreSQL member provider explicitly when supplying its credentials.");
            if (environment.IsProduction() && !operatorCommand && !rollback)
                throw new InvalidOperationException("Set Accounts:Provider to PostgreSQL for the production website. " +
                    "Use SQLiteEmergencyRollback only during a verified operator rollback.");
            if (rollback)
            {
                var configured = settings["Accounts:DataDirectory"];
                if (string.IsNullOrWhiteSpace(configured) || !Path.IsPathFullyQualified(configured) ||
                    !PrivateFilePermissions.IsPrivateSqliteCheckpoint(directory) ||
                    !string.Equals(directory, configured, StringComparison.Ordinal) &&
                    !PrivateFilePermissions.IsPrivateSqliteCheckpoint(configured))
                    throw new InvalidOperationException("Select the protected account directory containing the verified SQLite rollback checkpoint.");
            }
            return new AccountStore(directory, null, founder, rollback, dailyEmailCodeLimit);
        }

        if (!provider.Equals("PostgreSQL", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Unknown member database provider.");
        if (string.IsNullOrWhiteSpace(file) || !Path.IsPathFullyQualified(file))
            throw new InvalidOperationException("Supply an absolute private PostgreSQL member credential-file path.");

        try
        {
            var target = AccountPaths.ResolveOutsideWebRoot(file, environment);
            var credential = new FileInfo(target);
            if (!credential.Exists || credential.Length is 0 or > 65_536 || !PrivateFilePermissions.IsPrivate(credential) ||
                (!OperatingSystem.IsWindows() && !PrivateFilePermissions.IsPrivate(new FileInfo(file))))
                throw new InvalidOperationException("Supply a private, owner-readable PostgreSQL member credential file.");
            return ForPostgreSql(directory, File.ReadAllText(target).Trim(), founderMemberId: founder,
                operatorCommand: operatorCommand, dailyEmailCodeLimit: dailyEmailCodeLimit);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException("The private PostgreSQL member credential file could not be read.");
        }
    }

    public static AccountStore ForPostgreSql(string dataDirectory, string connectionString,
        TimeProvider? clock = null, string? founderMemberId = null, bool operatorCommand = false,
        int? dailyEmailCodeLimit = null)
    {
        NpgsqlConnectionStringBuilder settings;
        try
        {
            settings = new NpgsqlConnectionStringBuilder(connectionString);
        }
        catch (Exception error) when (error is ArgumentException or FormatException or OverflowException or InvalidCastException)
        {
            throw new InvalidOperationException("The PostgreSQL member connection settings are invalid.");
        }

        if (settings.Database != PostgresDatabase || string.IsNullOrWhiteSpace(settings.Host) || settings.Host.Contains(',') ||
            !(settings.Username == RuntimeRole || operatorCommand && settings.Username == MigrationRole))
            throw new InvalidOperationException("Select the dedicated member database and the appropriate member role.");
        if (!(settings.Host.StartsWith('/') && Path.IsPathFullyQualified(settings.Host)) && settings.SslMode != SslMode.VerifyFull)
            throw new InvalidOperationException("TCP connections to the member database require SSL Mode=VerifyFull.");

        settings.SearchPath = "pg_catalog,member_private,member_public";
        settings.ApplicationName = "HeroesWatch members";
        settings.Multiplexing = false;
        settings.NoResetOnClose = false;
        settings.IncludeErrorDetail = false;
        settings.LogParameters = false;
        settings.PersistSecurityInfo = false;
        return new AccountStore(dataDirectory, clock, founderMemberId, settings.ConnectionString, operatorCommand,
            dailyEmailCodeLimit);
    }

    private static int? ParseDailyEmailCodeLimit(string? setting)
    {
        if (string.IsNullOrWhiteSpace(setting))
            return null;
        return int.TryParse(setting, NumberStyles.None, CultureInfo.InvariantCulture, out var limit) && limit is >= 10 and <= 5760
            ? limit : throw new InvalidOperationException("Set Accounts:Mail:DailyCodeLimit from 10 to 5760.");
    }

    private void CheckPostgreSqlSchema(DbConnection connection)
    {
        using var check = Command(connection, null, """
            SELECT v.version, current_database(), current_user,
                   (r.rolsuper OR r.rolcreatedb OR r.rolcreaterole OR r.rolreplication OR r.rolbypassrls OR
                    EXISTS (SELECT 1 FROM pg_catalog.pg_auth_members a WHERE a.member = r.oid)),
                   (d.datdba = r.oid OR has_database_privilege(d.oid, 'CREATE,TEMP,CONNECT WITH GRANT OPTION') OR
                    EXISTS (SELECT 1 FROM pg_catalog.pg_namespace n
                            WHERE n.nspname IN ('pg_catalog', 'public', 'member_private', 'member_public')
                              AND (n.nspowner = r.oid OR has_schema_privilege(n.oid, 'CREATE,USAGE WITH GRANT OPTION'))))
            FROM member_private.schema_version v
            JOIN pg_catalog.pg_roles r ON r.rolname = current_user
            JOIN pg_catalog.pg_database d ON d.datname = current_database()
            -- Revision 003 keeps the v2 boot marker for application rollback. Require its actual safeguards here.
            WHERE EXISTS (
                SELECT 1 FROM pg_catalog.pg_attribute a
                JOIN pg_catalog.pg_attrdef d ON d.adrelid = a.attrelid AND d.adnum = a.attnum
                WHERE a.attrelid = 'member_private.member_forum_reputation'::regclass
                  AND a.attname = 'updates_paused' AND a.atttypid = 'integer'::regtype
                  AND a.attnotnull AND NOT a.attisdropped AND a.attidentity = '' AND a.attgenerated = ''
                  AND pg_catalog.pg_get_expr(d.adbin, d.adrelid) = '0'
                  AND (SELECT count(DISTINCT pg_catalog.pg_get_expr(c.conbin, c.conrelid))
                       FROM pg_catalog.pg_constraint c
                       WHERE c.conrelid = a.attrelid AND c.contype = 'c' AND c.convalidated
                         AND (pg_catalog.to_jsonb(c)->>'conenforced')::boolean IS NOT FALSE
                         AND pg_catalog.pg_get_expr(c.conbin, c.conrelid) IN (
                             '(updates_paused = ANY (ARRAY[0, 1]))', '((updates_paused = 0) OR (lease_token IS NULL))')) = 2
            );
            """);
        string role;
        using (var row = check.ExecuteReader())
        {
            if (!row.Read() || row.GetInt32(0) != 2 || row.GetString(1) != PostgresDatabase || row.GetBoolean(3))
                throw new InvalidOperationException("The PostgreSQL member schema or role is unsuitable.");
            role = row.GetString(2);
            if (!(role == RuntimeRole && !row.GetBoolean(4) || operatorCommand && role == MigrationRole) || row.Read())
                throw new InvalidOperationException("The PostgreSQL member schema or role is unsuitable.");
        }

        if (role == RuntimeRole)
            CheckRuntimeGrants(connection);
    }

    private static void CheckRuntimeGrants(DbConnection connection)
    {
        // Match the table grants and the explicit mutable columns in deploy/members' versioned DDL.
        using var check = Command(connection, null, """
            WITH permitted (relation, table_privileges, update_columns) AS (VALUES
                ('member_private.schema_version'::regclass, '{SELECT}'::text[], NULL::name[]),
                ('member_private.member_statuses',         '{SELECT}',                    NULL),
                ('member_private.reputation_awards',       '{SELECT}',                    NULL),
                ('member_private.members',                 '{SELECT,INSERT}',             NULL),
                ('member_private.external_logins',         '{SELECT,INSERT}',             NULL),
                ('member_private.member_nicknames',        '{SELECT,INSERT,UPDATE}',      NULL),
                ('member_private.member_forum_reputation', '{SELECT,INSERT,UPDATE}',      NULL),
                ('member_private.member_forum_public_privacy','{SELECT,INSERT,DELETE}',   NULL),
                ('member_private.saved_community_profiles','{SELECT,INSERT,UPDATE,DELETE}',NULL),
                ('member_private.community_roster',        '{SELECT}',                    '{claimed_member_id}'),
                ('member_private.email_challenges',        '{SELECT,INSERT,DELETE}',      '{attempts_left}'),
                ('member_private.email_issuance',          '{SELECT,INSERT,DELETE}',      NULL),
                ('member_private.email_daily_admission',   '{SELECT,INSERT,DELETE}',      '{issued_count}'),
                ('member_private.member_sessions', '{SELECT,INSERT,DELETE}',
                    '{last_seen_at,revoked_at,link_provider,link_grant_hash,link_grant_expires_at}'),
                ('member_private.member_security_notifications', '{SELECT,INSERT,DELETE}',
                    '{attempts,next_attempt_at,lease_token,lease_until}'),
                ('member_public.member_public_profiles',   '{SELECT,INSERT,UPDATE}',      NULL),
                ('member_public.member_public_handles',    '{SELECT,INSERT}',             NULL)
            )
            SELECT EXISTS (
                SELECT 1 FROM pg_catalog.pg_class c
                JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
                LEFT JOIN permitted p ON p.relation = c.oid AND c.relkind = 'r'
                WHERE n.nspname IN ('member_private', 'member_public')
                  AND (pg_has_role(c.relowner, 'USAGE') OR EXISTS (
                      SELECT 1 FROM (
                          SELECT c.relacl AS acl, NULL::name AS column_name
                          UNION ALL
                          SELECT a.attacl, a.attname FROM pg_catalog.pg_attribute a
                          WHERE a.attrelid = c.oid AND a.attnum > 0 AND NOT a.attisdropped AND a.attacl IS NOT NULL
                      ) entries
                      CROSS JOIN LATERAL pg_catalog.aclexplode(entries.acl) g
                      WHERE CASE WHEN g.grantee = 0 THEN TRUE ELSE pg_has_role(g.grantee, 'USAGE') END
                        AND (g.is_grantable OR (g.privilege_type = ANY(p.table_privileges) OR
                             g.privilege_type = 'UPDATE' AND entries.column_name = ANY(p.update_columns)) IS NOT TRUE)
                  ))
            );
            """);
        if (check.ExecuteScalar() is not false)
            throw new InvalidOperationException("The PostgreSQL member runtime role has unexpected privileges.");
    }

    private DbConnection Open()
    {
        DbConnection connection = postgresConnectionString is null
            ? new SqliteConnection(connectionString)
            : new NpgsqlConnection(postgresConnectionString);
        try
        {
            connection.Open();
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    private static DbTransaction BeginWrite(DbConnection connection)
    {
        if (connection is SqliteConnection sqlite)
            return sqlite.BeginTransaction(deferred: false);

        // READ COMMITTED reacquires the latest snapshot after waiting for this database-local lock.
        // All member state transitions (including one-shot codes and public handle reservations) use it.
        var transaction = connection.BeginTransaction(IsolationLevel.ReadCommitted);
        try
        {
            using var gate = Command(connection, transaction, "SELECT pg_catalog.pg_advisory_xact_lock(1213683533, 1);");
            gate.ExecuteNonQuery();
            return transaction;
        }
        catch
        {
            transaction.Dispose();
            throw;
        }
    }

    private static string RosterOrder(DbConnection connection) => connection is SqliteConnection ? "r.rowid" : "r.import_order";

    private static DbCommand Command(DbConnection connection, DbTransaction? transaction, string sql,
        params (string Name, object? Value)[] parameters)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
            AddParameter(command, name, value);
        return command;
    }

    private static void AddParameter(DbCommand command, string name, object? value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        // All optional parameters in this store are text (IDs, handles, nicknames or their lookup keys).
        if (value is null)
            parameter.DbType = DbType.String;
        parameter.Value = value ?? DBNull.Value;
        command.Parameters.Add(parameter);
    }
}
