using System.Net;
using HeroesWatch.Web.Accounts;
using Microsoft.Data.Sqlite;
using Npgsql;

namespace HeroesWatch.MemberMigration;

internal static class Files
{
    private const UnixFileMode PrivateDirectory = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    internal static NpgsqlConnection OpenPostgres(string credentialFile)
    {
        var file = new FileInfo(credentialFile);
        if (!file.Exists || file.Length is 0 or > 65_536)
            throw new MigrationException("Provide a protected file containing the migrator connection string.");
        RequirePrivate(file);

        var settings = new NpgsqlConnectionStringBuilder(File.ReadAllText(credentialFile).Trim());
        var host = settings.Host ?? "";
        var socket = host.StartsWith('/') && Path.IsPathFullyQualified(host);
        var loopback = host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
            (IPAddress.TryParse(host, out var ip) && IPAddress.IsLoopback(ip));
        if (host.Contains(',') || !(socket || loopback && settings.SslMode == SslMode.VerifyFull) ||
            settings.Database != "heroeswatch_members" || settings.Username != "heroeswatch_members_migrator")
            throw new MigrationException("Use one local Unix socket or VerifyFull loopback, database heroeswatch_members and its migrator role.");

        settings.Pooling = false;
        settings.Multiplexing = false;
        settings.IncludeErrorDetail = false;
        settings.LogParameters = false;
        settings.PersistSecurityInfo = false;
        settings.ApplicationName = "HeroesWatch member migration";
        settings.SearchPath = "pg_catalog";
        var connection = new NpgsqlConnection(settings.ConnectionString);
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

    internal static SqliteConnection OpenSqlite(string path, bool readOnly)
    {
        var database = new FileInfo(path);
        if (!database.Exists)
            throw new MigrationException("The expected SQLite file is missing.");
        RequirePrivate(database);
        foreach (var suffix in new[] { "-wal", "-shm", "-journal" })
        {
            var sidecar = new FileInfo(path + suffix);
            if (sidecar.Exists || sidecar.LinkTarget is not null)
                RequirePrivate(sidecar);
        }

        var settings = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = readOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWrite,
            ForeignKeys = true,
            Pooling = false
        };
        var db = new SqliteConnection(settings.ConnectionString);
        try
        {
            db.Open();
            using var config = db.CreateCommand();
            config.CommandText = readOnly ? "PRAGMA trusted_schema=OFF; PRAGMA query_only=ON;" :
                "PRAGMA trusted_schema=OFF; PRAGMA journal_mode=DELETE; PRAGMA synchronous=FULL;";
            config.ExecuteNonQuery();
            return db;
        }
        catch
        {
            db.Dispose();
            throw;
        }
    }

    internal static DirectoryInfo CreateExportStage(string output)
    {
        var parent = Directory.GetParent(output);
        if (parent is null || !parent.Exists)
            throw new MigrationException("Create a private output directory before exporting.");
        RequirePrivate(parent);
        RequireFreshDestination(output);
        var stage = Path.Combine(parent.FullName, ".member-export-" + Guid.NewGuid().ToString("N"));
        return OperatingSystem.IsWindows() ? Directory.CreateDirectory(stage) : Directory.CreateDirectory(stage, PrivateDirectory);
    }

    internal static void RequireFreshDestination(string output)
    {
        foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" })
        {
            var name = output + suffix;
            if (File.Exists(name) || Directory.Exists(name) || new FileInfo(name).LinkTarget is not null)
                throw new MigrationException("Export requires a fresh SQLite filename, including unused journal filenames.");
        }
    }

    internal static void ProtectOutput(string path)
    {
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        RequirePrivate(new FileInfo(path));
    }

    private static void RequirePrivate(FileSystemInfo item)
    {
        if (item.LinkTarget is not null || (item.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new MigrationException("Use a private regular credential file or output directory.");
        if (!PrivateFilePermissions.IsPrivate(item))
            throw new MigrationException("Use a private member file or directory owned by the operator or a trusted administrator.");
    }
}
