using System.Data;
using System.Data.Common;
using Npgsql;

namespace HeroesWatch.MemberMigration;

internal sealed record Column(string Name, DbType Type, string? SqliteName = null)
{
    public string Identifier(bool postgres) => $"\"{(postgres ? Name : SqliteName ?? Name)}\"";

    public object Read(DbDataReader reader, int index)
    {
        var value = reader.GetValue(index);
        return value switch
        {
            DBNull => DBNull.Value,
            string text when Type == DbType.String => text,
            byte[] bytes when Type == DbType.Binary => bytes,
            long number when Type == DbType.Int32 => checked((int)number),
            int number when Type == DbType.Int32 => number,
            long number when Type == DbType.Int64 => number,
            int number when Type == DbType.Int64 => (long)number,
            _ => throw new MigrationException("A stored value does not match the member schema.")
        };
    }
}

internal sealed record MemberTable(string Schema, string Name, Column[] Columns, params string[] Order)
{
    public string Identifier(bool postgres) => postgres ? $"{Schema}.{Name}" : $"main.{Name}";

    public DbCommand Select(DbConnection db, DbTransaction tx)
    {
        var pg = db is NpgsqlConnection;
        var command = db.CreateCommand();
        command.Transaction = tx;
        var order = Order.Select(name =>
        {
            var column = Columns.Single(c => c.Name == name);
            var sort = column.Type == DbType.String ? (pg ? " COLLATE pg_catalog.\"C\"" : " COLLATE BINARY") : "";
            return column.Identifier(pg) + sort + " NULLS FIRST";
        });
        command.CommandText = $"SELECT {ColumnList(pg)} FROM {Identifier(pg)} ORDER BY {string.Join(", ", order)}";
        return command;
    }

    public DbCommand Insert(DbConnection db, DbTransaction tx)
    {
        var pg = db is NpgsqlConnection;
        var command = db.CreateCommand();
        command.Transaction = tx;
        var parameters = Columns.Select((column, index) =>
        {
            var parameter = command.CreateParameter();
            parameter.ParameterName = $"p{index}";
            parameter.DbType = column.Type;
            parameter.Value = DBNull.Value;
            command.Parameters.Add(parameter);
            return "@" + parameter.ParameterName;
        }).ToArray();
        command.CommandText = $"INSERT INTO {Identifier(pg)} ({ColumnList(pg)}) VALUES ({string.Join(", ", parameters)})";
        command.Prepare();
        return command;
    }

    private string ColumnList(bool pg) => string.Join(", ", Columns.Select(column => column.Identifier(pg)));
}

internal static class MemberTables
{
    private const string Private = "member_private";
    private const string Public = "member_public";
    private static Column Text(string name) => new(name, DbType.String);
    private static Column Bytes(string name) => new(name, DbType.Binary);
    private static Column Number(string name) => new(name, DbType.Int32);
    private static Column Long(string name) => new(name, DbType.Int64);

    // Insert parents first. Rows with no primary key are ordered by all their fields so duplicates compare exactly.
    public static readonly MemberTable[] All =
    [
        new(Private, "members", [Text("id"), Text("email")], "id"),
        new(Private, "community_roster", [new("import_order", DbType.Int64, "rowid"), Text("email"),
            Text("handle"), Text("handle_key"), Text("claimed_member_id"), Text("nickname_key"), Number("auto_link")],
            "import_order"),
        new(Private, "saved_community_profiles", [Text("member_id"), Text("handle")], "member_id"),
        new(Private, "member_nicknames", [Text("member_id"), Text("nickname"), Text("nickname_key")], "member_id"),
        new(Private, "external_logins", [Text("member_id"), Text("provider"), Text("subject")], "provider", "subject"),
        new(Private, "email_challenges", [Bytes("token_hash"), Bytes("code_hash"), Text("email"),
            Long("expires_at"), Number("attempts_left")], "token_hash"),
        new(Private, "email_issuance", [Text("email"), Long("issued_at")], "email", "issued_at"),
        new(Private, "member_forum_reputation", [Text("member_id"), Text("followed_handle"), Number("quality_points"),
            Number("red_stars"), Long("captured_at"), Long("failed_at"), Long("next_attempt_at"), Text("lease_token")],
            "member_id"),
        new(Private, "reputation_awards", [Text("event_id"), Text("member_id"), Number("points"),
            Text("reason"), Long("awarded_at")], "event_id"),
        new(Private, "member_statuses", [Text("member_id"), Text("status")], "member_id"),
        new(Public, "member_public_profiles", [Text("member_id"), Text("fallback_handle"), Text("canonical_handle"),
            Text("display_name")], "member_id"),
        new(Public, "member_public_handles", [Text("handle_key"), Text("handle"), Text("member_id")], "handle_key")
    ];
}
