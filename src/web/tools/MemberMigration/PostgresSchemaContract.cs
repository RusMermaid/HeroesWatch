using Npgsql;

namespace HeroesWatch.MemberMigration;

internal static class PostgresSchemaContract
{
    internal static void Check(NpgsqlConnection db, NpgsqlTransaction tx)
    {
        using var manifest = OpenResource("PostgresV2Manifest");
        var expected = new Dictionary<string, string>(StringComparer.Ordinal);
        while (manifest.ReadLine() is { } line)
        {
            var entry = line.Split('|', 2);
            expected.Add(entry[0], entry[1]);
        }

        using var sql = OpenResource("PostgresV2Catalog");
        using var command = Validation.Command(db, tx, sql.ReadToEnd());
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var relation = reader.GetString(0);
            if (!expected.Remove(relation, out var reference))
                throw new MigrationException("Unexpected table in the PostgreSQL v2 structural check.");
            if (!string.Equals(reference, reader.GetString(1), StringComparison.Ordinal))
                throw new MigrationException($"Column, constraint, index or identity metadata differs in {relation}.");
        }
        if (expected.Count != 0)
            throw new MigrationException("Missing table in the PostgreSQL v2 structural check.");
    }

    private static StreamReader OpenResource(string name) =>
        new(typeof(PostgresSchemaContract).Assembly.GetManifestResourceStream(name) ??
            throw new InvalidOperationException("The packaged member schema contract is missing."));
}
