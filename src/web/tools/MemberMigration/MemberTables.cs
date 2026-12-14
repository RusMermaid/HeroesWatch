using System.Data;
using System.Data.Common;
using Npgsql;

namespace HeroesWatch.MemberMigration;

internal sealed record Column(string Name, DbType Type, string? SqliteName = null,
    int FirstSqliteVersion = 4, string LegacyDefault = "NULL")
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
    public int FirstSqliteVersion { get; init; } = 4;
    public string? V4Source { get; init; }

    public string Identifier(bool postgres) => postgres ? $"{Schema}.{Name}" : $"main.{Name}";

    public DbCommand Select(DbConnection db, DbTransaction tx, int sqliteVersion = 6)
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
        var v4 = !pg && sqliteVersion == 4;
        var columns = Columns.Select(c => !pg && sqliteVersion < c.FirstSqliteVersion
            ? $"{c.LegacyDefault} AS {c.Identifier(pg)}" : c.Identifier(pg));
        var source = v4 && V4Source is not null ? V4Source : Identifier(pg);
        command.CommandText = $"SELECT {string.Join(", ", columns)} FROM {source} ORDER BY {string.Join(", ", order)}";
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
        new(Private, "email_issuance", [Text("email"), Long("issued_at"),
            new("requester_key", DbType.String, FirstSqliteVersion: 5),
            new("admission_tier", DbType.Int32, FirstSqliteVersion: 5, LegacyDefault: "0")],
            "email", "issued_at", "requester_key", "admission_tier"),
        new(Private, "member_forum_reputation", [Text("member_id"), Text("followed_handle"), Number("quality_points"),
            Number("red_stars"), Long("captured_at"), Long("failed_at"), Long("next_attempt_at"), Text("lease_token"),
            new("authenticated_source", DbType.Int32, FirstSqliteVersion: 5, LegacyDefault: "0"),
            new("updates_paused", DbType.Int32, FirstSqliteVersion: 6, LegacyDefault: "0")],
            "member_id"),
        new(Private, "member_forum_public_privacy", [Text("member_id")], "member_id")
        {
            FirstSqliteVersion = 5,
            V4Source = """
                (SELECT f.member_id FROM main.member_forum_reputation f
                 JOIN main.community_roster r ON r.claimed_member_id = f.member_id WHERE f.followed_handle IS NULL)
                """
        },
        new(Private, "reputation_awards", [Text("event_id"), Text("member_id"), Number("points"),
            Text("reason"), Long("awarded_at")], "event_id"),
        new(Private, "member_statuses", [Text("member_id"), Text("status")], "member_id"),
        new(Private, "email_daily_admission", [Long("bucket_start"), Number("admission_tier"), Number("issued_count")],
            "bucket_start", "admission_tier") { FirstSqliteVersion = 5 },
        new(Private, "member_sessions", [Bytes("session_hash"), Text("member_id"), Long("issued_at"), Long("last_seen_at"),
            Long("absolute_expires_at"), Long("revoked_at"), Text("link_provider"), Bytes("link_grant_hash"),
            Long("link_grant_expires_at")], "session_hash") { FirstSqliteVersion = 5 },
        new(Private, "member_security_notifications", [Text("event_id"), Text("member_id"), Text("provider"),
            Long("created_at"), Long("next_attempt_at"), Number("attempts"), Text("lease_token"), Long("lease_until")],
            "event_id") { FirstSqliteVersion = 5 },
        new(Public, "member_public_profiles", [Text("member_id"), Text("fallback_handle"), Text("canonical_handle"),
            Text("display_name")], "member_id"),
        new(Public, "member_public_handles", [Text("handle_key"), Text("handle"), Text("member_id")], "handle_key")
    ];

    public static IEnumerable<MemberTable> ForSqliteVersion(int version) =>
        All.Where(table => table.FirstSqliteVersion <= version);
}
