using System.Data;
using System.Data.Common;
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

    private AccountStore(string directory, TimeProvider? clock, string? founderMemberId, string postgres, bool operatorCommand)
        : this(directory, clock, founderMemberId)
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
        if (string.IsNullOrWhiteSpace(provider) || provider.Equals("SQLite", StringComparison.OrdinalIgnoreCase))
        {
            if (!string.IsNullOrWhiteSpace(file))
                throw new InvalidOperationException("Select the PostgreSQL member provider explicitly when supplying its credentials.");
            return new AccountStore(directory, founderMemberId: founder);
        }

        if (!provider.Equals("PostgreSQL", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Unknown member database provider.");
        if (string.IsNullOrWhiteSpace(file) || !Path.IsPathFullyQualified(file))
            throw new InvalidOperationException("Supply an absolute private PostgreSQL member credential-file path.");

        try
        {
            var target = AccountPaths.ResolveOutsideWebRoot(file, environment);
            var credential = new FileInfo(target);
            if (!credential.Exists || credential.Length is 0 or > 65_536 || !PrivateFilePermissions.IsPrivate(credential))
                throw new InvalidOperationException("Supply a private, owner-readable PostgreSQL member credential file.");
            return ForPostgreSql(directory, File.ReadAllText(target).Trim(), founderMemberId: founder,
                operatorCommand: operatorCommand);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException("The private PostgreSQL member credential file could not be read.");
        }
    }

    public static AccountStore ForPostgreSql(string dataDirectory, string connectionString,
        TimeProvider? clock = null, string? founderMemberId = null, bool operatorCommand = false)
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
        return new AccountStore(dataDirectory, clock, founderMemberId, settings.ConnectionString, operatorCommand);
    }

    private void CheckPostgreSqlSchema(DbConnection connection)
    {
        using var check = Command(connection, null, """
            SELECT v.version, current_database(), current_user,
                   (r.rolsuper OR r.rolcreatedb OR r.rolcreaterole OR r.rolreplication OR r.rolbypassrls OR
                    EXISTS (SELECT 1 FROM pg_catalog.pg_auth_members a WHERE a.member = r.oid)),
                   (has_database_privilege(current_user, current_database(), 'CREATE,TEMP') OR
                    COALESCE(has_schema_privilege(current_user, to_regnamespace('public'), 'CREATE'), FALSE) OR
                    has_schema_privilege(current_user, 'member_private', 'CREATE') OR
                    has_schema_privilege(current_user, 'member_public', 'CREATE'))
            FROM member_private.schema_version v
            JOIN pg_catalog.pg_roles r ON r.rolname = current_user;
            """);
        using var row = check.ExecuteReader();
        if (!row.Read() || row.GetInt32(0) != 1 || row.GetString(1) != PostgresDatabase || row.GetBoolean(3))
            throw new InvalidOperationException("The PostgreSQL member schema or role is unsuitable.");
        var role = row.GetString(2);
        if (!(role == RuntimeRole && !row.GetBoolean(4) || operatorCommand && role == MigrationRole) || row.Read())
            throw new InvalidOperationException("The PostgreSQL member schema or role is unsuitable.");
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
