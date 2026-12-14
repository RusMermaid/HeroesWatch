using Microsoft.Data.Sqlite;
using Npgsql;

namespace HeroesWatch.MemberMigration;

internal sealed class MigrationException(string message) : Exception(message) { }
internal sealed record MemberCheck(string Handle, string Status);

internal sealed record Options(string Operation, string SqlitePath, string PostgresFile, List<MemberCheck> Members)
{
    internal static Options Parse(string[] args)
    {
        const string usage = "Usage: MemberMigration import|verify|export --sqlite ABSOLUTE_PATH " +
            "--postgres-file ABSOLUTE_PATH [--check-member PUBLIC_HANDLE=STATUS ...]\n" +
            "       MemberMigration check-schema|check-legacy-rollback --postgres-file ABSOLUTE_PATH";
        if (args.Length < 5 || args.Length % 2 != 1 || args[0] is not ("import" or "verify" or "export"))
            throw new MigrationException(usage);
        string? sqlite = null, postgres = null;
        List<MemberCheck> members = [];
        for (var i = 1; i < args.Length; i += 2)
        {
            var value = args[i + 1];
            switch (args[i])
            {
                case "--sqlite" when sqlite is null && Path.IsPathFullyQualified(value):
                    sqlite = Path.GetFullPath(value);
                    break;
                case "--postgres-file" when postgres is null && Path.IsPathFullyQualified(value):
                    postgres = Path.GetFullPath(value);
                    break;
                case "--check-member":
                    var fields = value.Split('=');
                    if (fields.Length != 2 || fields[0].Length is 0 or > 256 ||
                        fields[1] is not ("Member" or "Founder" or "CoFounder" or "Moderator"))
                        throw new MigrationException(usage);
                    members.Add(new(fields[0], fields[1]));
                    break;
                default:
                    throw new MigrationException(usage);
            }
        }
        if (sqlite is null || postgres is null || sqlite == postgres)
            throw new MigrationException(usage);
        return new(args[0], sqlite, postgres, members);
    }
}

internal static class Program
{
    public static int Main(string[] args)
    {
        try
        {
            if (args is ["check-schema" or "check-legacy-rollback", "--postgres-file", var file] && Path.IsPathFullyQualified(file))
            {
                using var target = Files.OpenPostgres(Path.GetFullPath(file));
                using var transaction = target.BeginTransaction(System.Data.IsolationLevel.ReadCommitted);
                Validation.CheckPostgres(target, transaction);
                var legacy = args[0] == "check-legacy-rollback";
                if (legacy && Validation.Count(target, transaction,
                        "SELECT count(*) FROM member_private.member_forum_reputation WHERE updates_paused <> 0") != 0)
                    throw new MigrationException("A paused forum source requires a pause-aware website release.");
                transaction.Commit();
                Console.WriteLine("Verified PostgreSQL v2 member schema through migration 003 and migrator scope.");
                if (legacy)
                    Console.WriteLine("No forum updates were paused at this checkpoint. Keep writers stopped until rollback.");
                return 0;
            }
            var options = Options.Parse(args);
            using var pg = Files.OpenPostgres(options.PostgresFile);
            if (options.Operation == "export")
                Transfer.Export(pg, options);
            else
                Transfer.ImportOrVerify(pg, options);
            return 0;
        }
        catch (MigrationException e)
        {
            // Only fixed diagnostic text, table names from this binary, or numeric totals enter these messages.
            Console.Error.WriteLine(e.Message);
        }
        catch (PostgresException e)
        {
            Console.Error.WriteLine($"Member transfer stopped (PostgreSQL SQLSTATE {e.SqlState}).");
        }
        catch (SqliteException e)
        {
            Console.Error.WriteLine($"Member transfer stopped (SQLite error {e.SqliteErrorCode}).");
        }
        catch (Exception e)
        {
            // Driver messages and exception details can contain member values or connection information.
            Console.Error.WriteLine($"Member transfer stopped ({e.GetType().Name}).");
        }
        return 1;
    }
}
