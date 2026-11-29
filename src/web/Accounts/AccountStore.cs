using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace HeroesWatch.Web.Accounts;

public sealed class AccountStore
{
    private const int CodeAttempts = 5;
    private const int ResendSeconds = 60;
    private const int PerAddressHourlyLimit = 5;
    private const int GlobalHourlyLimit = 240;

    private readonly string directory;
    private readonly string connectionString;
    private readonly TimeProvider clock;

    public AccountStore(string dataDirectory, TimeProvider? clock = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        directory = Path.GetFullPath(dataDirectory);
        this.clock = clock ?? TimeProvider.System;
        connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(directory, "accounts.sqlite3"),
            ForeignKeys = true,
            DefaultTimeout = 5
        }.ToString();
    }

    public void Initialize()
    {
        if (OperatingSystem.IsWindows())
            Directory.CreateDirectory(directory);
        else
            Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        using var connection = Open();
        using var journal = Command(connection, null, "PRAGMA journal_mode = WAL;");
        journal.ExecuteNonQuery();

        using var transaction = connection.BeginTransaction(deferred: false);
        using var schema = Command(connection, transaction, """
            CREATE TABLE IF NOT EXISTS members (
                id TEXT PRIMARY KEY NOT NULL,
                email TEXT UNIQUE NOT NULL
            );
            CREATE TABLE IF NOT EXISTS community_roster (
                email TEXT PRIMARY KEY NOT NULL,
                handle TEXT NOT NULL,
                handle_key TEXT UNIQUE NOT NULL,
                claimed_member_id TEXT UNIQUE REFERENCES members(id)
            );
            CREATE TABLE IF NOT EXISTS saved_community_profiles (
                member_id TEXT PRIMARY KEY REFERENCES members(id) ON DELETE CASCADE,
                handle TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS external_logins (
                provider TEXT NOT NULL,
                subject TEXT NOT NULL,
                member_id TEXT NOT NULL REFERENCES members(id) ON DELETE CASCADE,
                PRIMARY KEY (provider, subject),
                UNIQUE (member_id, provider)
            );
            CREATE TABLE IF NOT EXISTS email_challenges (
                token_hash BLOB PRIMARY KEY NOT NULL,
                code_hash BLOB NOT NULL,
                email TEXT NOT NULL,
                expires_at INTEGER NOT NULL,
                attempts_left INTEGER NOT NULL
            );
            CREATE TABLE IF NOT EXISTS email_issuance (
                email TEXT NOT NULL,
                issued_at INTEGER NOT NULL
            );
            CREATE INDEX IF NOT EXISTS issuance_by_time ON email_issuance(issued_at);
            CREATE INDEX IF NOT EXISTS issuance_by_email ON email_issuance(email, issued_at);
            """);
        schema.ExecuteNonQuery();
        using var version = Command(connection, transaction, "PRAGMA user_version;");
        if (Convert.ToInt64(version.ExecuteScalar(), CultureInfo.InvariantCulture) == 0)
        {
            // The first release stored an expiry ten minutes after issuance.
            using var migrate = Command(connection, transaction, """
                UPDATE email_challenges SET expires_at = expires_at - 600 + $seconds;
                PRAGMA user_version = 1;
                """, ("$seconds", SignInLifetime.Seconds));
            migrate.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    public static string? NormalizeEmail(string? email)
    {
        if (string.IsNullOrWhiteSpace(email) || email.Length > 320 || email.Any(char.IsControl))
            return null;

        var input = email.Trim();
        var at = input.IndexOf('@');
        if (at < 1 || at > 64 || at != input.LastIndexOf('@') || at == input.Length - 1)
            return null;

        var local = input[..at];
        const string punctuation = "!#$%&'*+-/=?^_`{|}~.";
        if (local[0] == '.' || local[^1] == '.' || local.Contains("..", StringComparison.Ordinal) ||
            local.Any(ch => !char.IsAsciiLetterOrDigit(ch) && !punctuation.Contains(ch)))
            return null;

        string domain;
        try
        {
            domain = new IdnMapping { UseStd3AsciiRules = true }.GetAscii(input[(at + 1)..]);
        }
        catch (ArgumentException)
        {
            return null;
        }

        if (!domain.Contains('.') || domain.EndsWith('.') || local.Length + domain.Length + 1 > 254)
            return null;
        // The receiving mail system decides whether the local part is case-sensitive.
        return string.Concat(local, "@", domain.ToLowerInvariant());
    }

    public EmailChallenge? StartEmailChallenge(string email, DateTimeOffset? pendingDeadline = null)
    {
        var address = NormalizeEmail(email);
        if (address is null)
            return null;

        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        var now = clock.GetUtcNow().ToUnixTimeSeconds();
        var expiry = Math.Min(now + SignInLifetime.Seconds, pendingDeadline?.ToUnixTimeSeconds() ?? long.MaxValue);
        if (expiry <= now)
            return null;
        using var cleanup = Command(connection, transaction, """
            DELETE FROM email_challenges WHERE expires_at <= $now;
            DELETE FROM email_issuance WHERE issued_at <= $hour_ago;
            """, ("$now", now), ("$hour_ago", now - 3600));
        cleanup.ExecuteNonQuery();

        using var budget = Command(connection, transaction, """
            SELECT (SELECT COUNT(*) FROM email_issuance) < $global_limit
               AND (SELECT COUNT(*) FROM email_issuance WHERE email = $email) < $address_limit
               AND NOT EXISTS (
                   SELECT 1 FROM email_issuance WHERE email = $email AND issued_at > $last_send
               );
            """, ("$email", address), ("$global_limit", GlobalHourlyLimit),
            ("$address_limit", PerAddressHourlyLimit), ("$last_send", now - ResendSeconds));
        if (Convert.ToInt64(budget.ExecuteScalar(), CultureInfo.InvariantCulture) == 0)
        {
            transaction.Commit();
            return null;
        }

        var token = RandomNumberGenerator.GetBytes(32);
        var code = RandomNumberGenerator.GetInt32(100_000_000).ToString("D8", CultureInfo.InvariantCulture);
        using var insert = Command(connection, transaction, """
            INSERT INTO email_issuance (email, issued_at) VALUES ($email, $now);
            INSERT INTO email_challenges (token_hash, code_hash, email, expires_at, attempts_left)
            VALUES ($token_hash, $code_hash, $email, $expiry, $attempts);
            """, ("$email", address), ("$now", now), ("$token_hash", SHA256.HashData(token)),
            ("$code_hash", DigestCode(token, code)), ("$expiry", expiry), ("$attempts", CodeAttempts));
        insert.ExecuteNonQuery();
        transaction.Commit();
        return new EmailChallenge(Convert.ToHexStringLower(token), code, address, DateTimeOffset.FromUnixTimeSeconds(expiry));
    }

    public Member? ConsumeEmailChallenge(string token, string code)
    {
        var key = DecodeToken(token);
        if (key is null)
            return null;

        var tokenHash = SHA256.HashData(key);
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        using var challenge = Command(connection, transaction, """
            SELECT email, code_hash FROM email_challenges
            WHERE token_hash = $hash AND expires_at > $now AND attempts_left > 0;
            """, ("$hash", tokenHash), ("$now", clock.GetUtcNow().ToUnixTimeSeconds()));

        string address;
        byte[] digest;
        using (var reader = challenge.ExecuteReader())
        {
            if (!reader.Read())
                return null;
            address = reader.GetString(0);
            digest = reader.GetFieldValue<byte[]>(1);
        }

        if (code is not { Length: 8 } || !code.All(char.IsAsciiDigit) ||
            !CryptographicOperations.FixedTimeEquals(digest, DigestCode(key, code)))
        {
            using var attempt = Command(connection, transaction, """
                UPDATE email_challenges SET attempts_left = attempts_left - 1 WHERE token_hash = $hash;
                DELETE FROM email_challenges WHERE token_hash = $hash AND attempts_left <= 0;
                """, ("$hash", tokenHash));
            attempt.ExecuteNonQuery();
            transaction.Commit();
            return null;
        }

        using var consume = Command(connection, transaction,
            "DELETE FROM email_challenges WHERE token_hash = $hash;", ("$hash", tokenHash));
        consume.ExecuteNonQuery();
        var member = FindByEmail(connection, transaction, address) ?? CreateMember(connection, transaction, address);
        transaction.Commit();
        return member;
    }

    public void CancelEmailChallenge(string token)
    {
        if (DecodeToken(token) is not { } key)
            return;
        using var connection = Open();
        using var cancel = Command(connection, null,
            "DELETE FROM email_challenges WHERE token_hash = $hash;", ("$hash", SHA256.HashData(key)));
        cancel.ExecuteNonQuery();
    }

    public Member? FindMember(string id)
    {
        using var connection = Open();
        return FindById(connection, null, id);
    }

    public ExternalLoginResult SignInExternal(
        string provider, string subject, string? email, bool emailIsTrusted, string? currentMemberId = null)
    {
        var scheme = provider?.ToUpperInvariant() switch
        {
            "GOOGLE" => "Google",
            "YANDEX" => "Yandex",
            _ => null
        };
        if (scheme is null || string.IsNullOrWhiteSpace(subject) || subject.Length > 255 || subject.Any(char.IsControl))
            return new(ExternalLoginStatus.Conflict);

        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        using var lookup = Command(connection, transaction, """
            SELECT m.id, m.email, r.handle
              FROM external_logins AS x JOIN members AS m ON x.member_id = m.id
              LEFT JOIN community_roster AS r ON r.claimed_member_id = m.id
             WHERE x.provider = $provider AND x.subject = $subject;
            """, ("$provider", scheme), ("$subject", subject));
        var owner = ReadMember(lookup);
        if (owner is not null)
        {
            if (currentMemberId is null)
                return new(ExternalLoginStatus.SignedIn, owner);
            return currentMemberId == owner.Id
                ? new(ExternalLoginStatus.Linked, owner)
                : new(ExternalLoginStatus.Conflict);
        }

        Member member;
        if (currentMemberId is not null)
        {
            var signedIn = FindById(connection, transaction, currentMemberId);
            if (signedIn is null)
                return new(ExternalLoginStatus.Conflict);

            using var occupied = Command(connection, transaction, """
                SELECT 1 FROM external_logins WHERE member_id = $id AND provider = $provider;
                """, ("$id", signedIn.Id), ("$provider", scheme));
            if (occupied.ExecuteScalar() is not null)
                return new(ExternalLoginStatus.Conflict);
            member = signedIn;
        }
        else
        {
            // An email claim never attaches a previously unknown subject to an existing member.
            var address = NormalizeEmail(email);
            if (!emailIsTrusted || address is null || FindByEmail(connection, transaction, address) is not null)
                return new(ExternalLoginStatus.EmailProofRequired);
            member = CreateMember(connection, transaction, address);
        }

        using var bind = Command(connection, transaction, """
            INSERT INTO external_logins (provider, subject, member_id) VALUES ($provider, $subject, $id);
            """, ("$provider", scheme), ("$subject", subject), ("$id", member.Id));
        bind.ExecuteNonQuery();
        transaction.Commit();
        return new(currentMemberId is null ? ExternalLoginStatus.SignedIn : ExternalLoginStatus.Linked, member);
    }

    public int ImportCommunityRoster(IReadOnlyList<CommunityRosterEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var emails = new HashSet<string>(StringComparer.Ordinal);
        var handles = new HashSet<string>(StringComparer.Ordinal);
        var added = 0;
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        for (var index = 0; index < entries.Count; index++)
        {
            var entry = entries[index];
            var email = NormalizeEmail(entry?.Email);
            var raw = entry?.Handle;
            if (email is null || string.IsNullOrWhiteSpace(raw) || raw.Length > 64 ||
                raw.Any(c => char.IsControl(c) || char.GetUnicodeCategory(c) == UnicodeCategory.Format))
                throw new ArgumentException($"Invalid email address or forum handle at roster entry {index + 1}.");

            var handle = raw.Trim().Normalize();
            var handleKey = handle.Normalize(NormalizationForm.FormKC).ToUpperInvariant();
            if (!emails.Add(email) || !handles.Add(handleKey))
                throw new ArgumentException($"Repeated email address or forum handle at roster entry {index + 1}.");

            using var previous = Command(connection, transaction, """
                SELECT email, handle_key FROM community_roster WHERE email = $email OR handle_key = $key;
                """, ("$email", email), ("$key", handleKey));
            using (var reader = previous.ExecuteReader())
            {
                if (reader.Read())
                {
                    if (reader.GetString(0) != email || reader.GetString(1) != handleKey)
                        throw new InvalidOperationException($"Roster entry {index + 1} conflicts with an existing record.");
                    continue;
                }
            }

            using var insert = Command(connection, transaction, """
                INSERT INTO community_roster (email, handle, handle_key) VALUES ($email, $handle, $key);
                """, ("$email", email), ("$handle", handle), ("$key", handleKey));
            added += insert.ExecuteNonQuery();
        }
        transaction.Commit();
        return added;
    }

    public CommunityMigration? FindCommunityMigration(string memberId)
    {
        using var connection = Open();
        using var pending = Command(connection, null, """
            SELECT r.handle FROM community_roster AS r JOIN members AS m ON m.email = r.email
            WHERE m.id = $id AND r.claimed_member_id IS NULL;
            """, ("$id", memberId));
        return pending.ExecuteScalar() is string handle ? new(handle) : null;
    }

    public string? GetSavedCommunityProfile(string memberId)
    {
        using var connection = Open();
        using var query = Command(connection, null,
            "SELECT handle FROM saved_community_profiles WHERE member_id = $id;", ("$id", memberId));
        return query.ExecuteScalar() as string;
    }

    public void SaveCommunityProfile(string memberId, string? handle)
    {
        if (handle is not null && (handle.Length > 64 || handle.Any(c =>
            char.IsControl(c) || char.GetUnicodeCategory(c) is UnicodeCategory.Format
                or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)))
            throw new ArgumentException("Invalid forum handle.", nameof(handle));

        using var connection = Open();
        if (string.IsNullOrWhiteSpace(handle))
        {
            using var remove = Command(connection, null,
                "DELETE FROM saved_community_profiles WHERE member_id = $id;", ("$id", memberId));
            remove.ExecuteNonQuery();
            return;
        }

        var value = handle.Trim().Normalize();
        if (value.Length > 64)
            throw new ArgumentException("Invalid forum handle.", nameof(handle));
        using var save = Command(connection, null, """
            INSERT INTO saved_community_profiles (member_id, handle) VALUES ($id, $handle)
            ON CONFLICT(member_id) DO UPDATE SET handle = excluded.handle;
            """, ("$id", memberId), ("$handle", value));
        save.ExecuteNonQuery();
    }

    public bool ClaimCommunityMigration(string memberId)
    {
        using var connection = Open();
        using var claim = Command(connection, null, """
            UPDATE community_roster SET claimed_member_id = $id
            WHERE email = (SELECT email FROM members WHERE id = $id)
              AND (claimed_member_id IS NULL OR claimed_member_id = $id);
            """, ("$id", memberId));
        return claim.ExecuteNonQuery() == 1;
    }

    public IReadOnlyList<string> GetLinkedProviders(string memberId)
    {
        using var connection = Open();
        using var query = Command(connection, null,
            "SELECT provider FROM external_logins WHERE member_id = $id ORDER BY provider;", ("$id", memberId));
        using var reader = query.ExecuteReader();
        var providers = new List<string>();
        while (reader.Read())
            providers.Add(reader.GetString(0));
        return providers;
    }

    private static byte[]? DecodeToken(string? token) =>
        token is { Length: 64 } && token.All(char.IsAsciiHexDigit) ? Convert.FromHexString(token) : null;

    // The browser's protected challenge token supplies the HMAC key. SQLite holds only its hash.
    private static byte[] DigestCode(byte[] token, string code) =>
        HMACSHA256.HashData(token, Encoding.ASCII.GetBytes(code));

    private static Member? FindByEmail(SqliteConnection connection, SqliteTransaction transaction, string email)
    {
        using var query = Command(connection, transaction, """
            SELECT m.id, m.email, r.handle FROM members AS m
            LEFT JOIN community_roster AS r ON r.claimed_member_id = m.id WHERE m.email = $email;
            """, ("$email", email));
        return ReadMember(query);
    }

    private static Member? FindById(SqliteConnection connection, SqliteTransaction? transaction, string id)
    {
        using var query = Command(connection, transaction, """
            SELECT m.id, m.email, r.handle FROM members AS m
            LEFT JOIN community_roster AS r ON r.claimed_member_id = m.id WHERE m.id = $id;
            """, ("$id", id));
        return ReadMember(query);
    }

    private static Member? ReadMember(SqliteCommand query)
    {
        using var reader = query.ExecuteReader();
        if (!reader.Read())
            return null;
        return new Member(reader.GetString(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2));
    }

    private static Member CreateMember(SqliteConnection connection, SqliteTransaction transaction, string email)
    {
        var id = Guid.NewGuid().ToString("N");
        using var create = Command(connection, transaction,
            "INSERT INTO members (id, email) VALUES ($id, $email);", ("$id", id), ("$email", email));
        create.ExecuteNonQuery();
        return new(id, email, null);
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(connectionString);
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

    private static SqliteCommand Command(SqliteConnection connection, SqliteTransaction? transaction, string sql,
        params (string Name, object? Value)[] parameters)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }
}
