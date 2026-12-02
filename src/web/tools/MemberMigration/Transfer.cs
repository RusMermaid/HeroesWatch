using System.Data;
using System.Data.Common;
using System.Globalization;
using HeroesWatch.Web.Accounts;
using Microsoft.Data.Sqlite;
using Npgsql;

namespace HeroesWatch.MemberMigration;

internal static class Transfer
{
    internal static void ImportOrVerify(NpgsqlConnection pg, Options options)
    {
        using var sqlite = Files.OpenSqlite(options.SqlitePath, readOnly: true);
        var dataVersion = DataVersion(sqlite);
        using var sqliteTx = sqlite.BeginTransaction(deferred: true);
        var sourceVersion = Validation.CheckSqlite(sqlite, sqliteTx);
        Validation.CheckProfiles(sqlite, sqliteTx);
        using var pgTx = pg.BeginTransaction(IsolationLevel.ReadCommitted);
        Validation.CheckPostgres(pg, pgTx);

        var imported = options.Operation == "import" && IsEmpty(pg, pgTx);
        if (imported)
            Copy(sqlite, sqliteTx, pg, pgTx, sourceVersion);

        var counts = Compare(sqlite, sqliteTx, pg, pgTx, sourceVersion);
        CheckRosterSequence(pg, pgTx, repair: options.Operation == "import");
        Validation.CheckProfiles(pg, pgTx);
        Validation.CheckMembers(sqlite, sqliteTx, pg, pgTx, options.Members);
        sqliteTx.Commit();
        if (DataVersion(sqlite) != dataVersion)
            throw new MigrationException("The SQLite source changed during verification. Quiesce writers and repeat.");
        pgTx.Commit();
        Report(imported ? "Imported and verified" : "Verified exact match", counts, options.Members.Count);
    }

    internal static void Export(NpgsqlConnection pg, Options options)
    {
        var directory = Files.CreateExportStage(options.SqlitePath);
        try
        {
            var staging = Path.Combine(directory.FullName, "accounts.sqlite3");
            // Reuse the actual application's SQLite schema creation. No historical source is opened for writing.
            new AccountStore(directory.FullName).Initialize();
            SqliteConnection.ClearAllPools();
            Files.ProtectOutput(staging);

            using var pgTx = pg.BeginTransaction(IsolationLevel.ReadCommitted);
            Validation.CheckPostgres(pg, pgTx);
            Validation.CheckProfiles(pg, pgTx);
            long[] counts;
            using (var sqlite = Files.OpenSqlite(staging, readOnly: false))
            using (var sqliteTx = sqlite.BeginTransaction(deferred: false))
            {
                var version = Validation.CheckSqlite(sqlite, sqliteTx);
                if (version != 5)
                    throw new MigrationException("The current SQLite initializer did not produce the required v5 rollback template.");
                if (!IsEmpty(sqlite, sqliteTx))
                    throw new MigrationException("The current SQLite initializer produced a populated rollback template.");
                Copy(pg, pgTx, sqlite, sqliteTx, version);
                Validation.CheckSqlite(sqlite, sqliteTx);
                Validation.CheckProfiles(sqlite, sqliteTx);
                counts = Compare(sqlite, sqliteTx, pg, pgTx, version);
                Validation.CheckMembers(pg, pgTx, sqlite, sqliteTx, options.Members);
                sqliteTx.Commit();
            }
            if (File.Exists(staging + "-wal") || File.Exists(staging + "-shm") || File.Exists(staging + "-journal"))
                throw new MigrationException("The rollback copy has an outstanding SQLite journal.");
            Files.ProtectOutput(staging);
            pgTx.Commit();
            Files.RequireFreshDestination(options.SqlitePath);
            File.Move(staging, options.SqlitePath, overwrite: false);
            Report("Exported and verified a fresh rollback copy", counts, options.Members.Count);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static void CheckRosterSequence(NpgsqlConnection pg, NpgsqlTransaction tx, bool repair)
    {
        var lastOrder = Validation.Count(pg, tx, "SELECT COALESCE(max(import_order),0) FROM member_private.community_roster");
        using var sequence = Validation.Command(pg, tx,
            "SELECT last_value,is_called FROM member_private.community_roster_import_order_seq");
        using (var reader = sequence.ExecuteReader())
        {
            reader.Read();
            var lastValue = reader.GetInt64(0);
            if (lastValue > lastOrder || (lastValue == lastOrder && reader.GetBoolean(1)))
                return;
        }
        if (!repair)
            throw new MigrationException("The PostgreSQL roster sequence is behind the copied rows.");
        // ALTER ... RESTART is transactional. Never rewind an existing sequence on a matching replay.
        var next = checked(Math.Max(0, lastOrder) + 1).ToString(CultureInfo.InvariantCulture);
        using var restart = Validation.Command(pg, tx,
            $"ALTER TABLE member_private.community_roster ALTER COLUMN import_order RESTART WITH {next}");
        restart.ExecuteNonQuery();
    }

    private static long DataVersion(SqliteConnection sqlite)
    {
        using var command = sqlite.CreateCommand();
        command.CommandText = "PRAGMA main.data_version";
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    private static bool IsEmpty(DbConnection db, DbTransaction tx)
    {
        var pg = db is NpgsqlConnection;
        foreach (var table in MemberTables.All)
        {
            if (Validation.Count(db, tx, $"SELECT COUNT(*) FROM {table.Identifier(pg)}") != 0)
                return false;
        }
        return true;
    }

    private static void Copy(DbConnection source, DbTransaction sourceTx, DbConnection target, DbTransaction targetTx,
        int sqliteVersion)
    {
        foreach (var table in MemberTables.All)
        {
            if (table.FirstSqliteVersion > sqliteVersion && table.V4Source is null)
                continue;
            using var select = table.Select(source, sourceTx, sqliteVersion);
            using var reader = select.ExecuteReader();
            using var write = table.Insert(target, targetTx);
            while (reader.Read())
            {
                for (var i = 0; i < table.Columns.Length; i++)
                    write.Parameters[i].Value = table.Columns[i].Read(reader, i);
                write.ExecuteNonQuery();
            }
        }
    }

    private static long[] Compare(SqliteConnection sqlite, SqliteTransaction sqliteTx, NpgsqlConnection pg,
        NpgsqlTransaction pgTx, int sqliteVersion)
    {
        var counts = new long[MemberTables.All.Length];
        for (var index = 0; index < MemberTables.All.Length; index++)
        {
            var table = MemberTables.All[index];
            if (table.FirstSqliteVersion > sqliteVersion && table.V4Source is null)
            {
                // A v4 snapshot has neither security table. An exact destination must have no rows in either one.
                if (Validation.Count(pg, pgTx, $"SELECT count(*) FROM {table.Identifier(true)}") != 0)
                    throw Mismatch(table);
                continue;
            }
            using var sqliteSelect = table.Select(sqlite, sqliteTx, sqliteVersion);
            using var pgSelect = table.Select(pg, pgTx);
            using var left = sqliteSelect.ExecuteReader();
            using var right = pgSelect.ExecuteReader();
            while (left.Read())
            {
                if (!right.Read())
                    throw Mismatch(table);
                for (var column = 0; column < table.Columns.Length; column++)
                {
                    var a = table.Columns[column].Read(left, column);
                    var b = table.Columns[column].Read(right, column);
                    if (a is byte[] bytes && b is byte[] other ? !bytes.AsSpan().SequenceEqual(other) : !Equals(a, b))
                        throw Mismatch(table);
                }
                counts[index]++;
            }
            if (right.Read())
                throw Mismatch(table);
        }
        return counts;
    }

    private static MigrationException Mismatch(MemberTable table) =>
        new($"Member data differs in {table.Name}. Nothing was overwritten.");

    private static void Report(string action, long[] counts, int checks)
    {
        Console.WriteLine($"{action}. Compared all {counts.Length} member tables and {counts.Sum()} rows.");
        Console.WriteLine($"Verified {checks} requested member checkpoints (canonical URL, stable ID, status and sign-in bindings).");
    }
}
