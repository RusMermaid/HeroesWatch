using System.Data.Common;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace HeroesWatch.Web.Accounts;

public sealed partial class AccountStore
{
    private const int CodeAttempts = 5;
    private const int ResendSeconds = 60;
    private const int PerAddressHourlyLimit = 5;
    private const int GlobalHourlyLimit = 240;
    private const string MemberQuery = """
        SELECT m.id, m.email, r.handle, n.nickname, p.canonical_handle FROM members AS m
        LEFT JOIN community_roster AS r ON r.claimed_member_id = m.id
        LEFT JOIN member_nicknames AS n ON n.member_id = m.id
        LEFT JOIN member_public_profiles AS p ON p.member_id = m.id
        """;

    private readonly string directory;
    internal string DataDirectory => directory;
    private readonly string connectionString;
    private readonly TimeProvider clock;
    private readonly string? founderMemberId;

    public AccountStore(string dataDirectory, TimeProvider? clock = null, string? founderMemberId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        directory = Path.GetFullPath(dataDirectory);
        this.clock = clock ?? TimeProvider.System;
        this.founderMemberId = Guid.TryParseExact(founderMemberId, "N", out _) ? founderMemberId : null;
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

        if (postgresConnectionString is not null)
        {
            try
            {
                using var postgres = Open();
                CheckPostgreSqlSchema(postgres);
            }
            catch (DbException)
            {
                throw new InvalidOperationException("Unable to open the dedicated PostgreSQL member schema with the configured role.");
            }
            return;
        }

        using var connection = (SqliteConnection)Open();
        using var journal = Command(connection, null, "PRAGMA journal_mode = WAL;");
        journal.ExecuteNonQuery();

        using var transaction = BeginWrite(connection);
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
            CREATE TABLE IF NOT EXISTS member_nicknames (
                member_id TEXT PRIMARY KEY NOT NULL REFERENCES members(id) ON DELETE CASCADE,
                nickname TEXT NOT NULL,
                nickname_key TEXT UNIQUE NOT NULL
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
        var schemaVersion = Convert.ToInt64(version.ExecuteScalar(), CultureInfo.InvariantCulture);
        if (schemaVersion == 0)
        {
            // The first release stored an expiry ten minutes after issuance.
            using var migrate = Command(connection, transaction, """
                UPDATE email_challenges SET expires_at = expires_at - 600 + @seconds;
                PRAGMA user_version = 1;
                """, ("@seconds", SignInLifetime.Seconds));
            migrate.ExecuteNonQuery();
        }
        if (schemaVersion < 2)
        {
            using var nicknames = Command(connection, transaction, """
                ALTER TABLE community_roster ADD COLUMN nickname_key TEXT;
                ALTER TABLE community_roster ADD COLUMN auto_link INTEGER NOT NULL DEFAULT 0;
                CREATE INDEX roster_by_nickname ON community_roster(nickname_key) WHERE nickname_key IS NOT NULL;
                PRAGMA user_version = 2;
                """);
            nicknames.ExecuteNonQuery();
        }

        // Also picks up roster entries written by a previous app version during a rollback.
        connection.CreateFunction("hw_nickname_key", (string handle) => LocalNickname.FromForumHandle(handle)?.Key,
            isDeterministic: true);
        using var keys = Command(connection, transaction, """
            UPDATE community_roster SET nickname_key = hw_nickname_key(handle)
            WHERE nickname_key IS NULL AND hw_nickname_key(handle) IS NOT NULL;
            """);
        keys.ExecuteNonQuery();
        if (schemaVersion < 3)
            MigratePublicProfiles(connection, transaction);
        if (schemaVersion < 4)
        {
            using var statuses = Command(connection, transaction, """
                CREATE TABLE IF NOT EXISTS member_statuses (
                    member_id TEXT PRIMARY KEY NOT NULL REFERENCES members(id) ON DELETE CASCADE,
                    status TEXT NOT NULL CHECK(status IN ('Member', 'Founder', 'CoFounder', 'Moderator'))
                );
                PRAGMA user_version = 4;
                """);
            statuses.ExecuteNonQuery();
        }

        RepairMissingPublicProfiles(connection, transaction);
        AttachApprovedProfiles(connection, transaction);
        connection.CreateCollation("hw_forum_handle", CompareForumHandles);
        InitializeReputation(connection, transaction);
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
        using var transaction = BeginWrite(connection);
        var now = clock.GetUtcNow().ToUnixTimeSeconds();
        var expiry = Math.Min(now + SignInLifetime.Seconds, pendingDeadline?.ToUnixTimeSeconds() ?? long.MaxValue);
        if (expiry <= now)
            return null;
        using var cleanup = Command(connection, transaction, """
            DELETE FROM email_challenges WHERE expires_at <= @now;
            DELETE FROM email_issuance WHERE issued_at <= @hour_ago;
            """, ("@now", now), ("@hour_ago", now - 3600));
        cleanup.ExecuteNonQuery();

        using var budget = Command(connection, transaction, """
            SELECT (SELECT COUNT(*) FROM email_issuance) < @global_limit
               AND (SELECT COUNT(*) FROM email_issuance WHERE email = @email) < @address_limit
               AND NOT EXISTS (
                   SELECT 1 FROM email_issuance WHERE email = @email AND issued_at > @last_send
               );
            """, ("@email", address), ("@global_limit", GlobalHourlyLimit),
            ("@address_limit", PerAddressHourlyLimit), ("@last_send", now - ResendSeconds));
        if (Convert.ToInt64(budget.ExecuteScalar(), CultureInfo.InvariantCulture) == 0)
        {
            transaction.Commit();
            return null;
        }

        var token = RandomNumberGenerator.GetBytes(32);
        var code = RandomNumberGenerator.GetInt32(100_000_000).ToString("D8", CultureInfo.InvariantCulture);
        using var insert = Command(connection, transaction, """
            INSERT INTO email_issuance (email, issued_at) VALUES (@email, @now);
            INSERT INTO email_challenges (token_hash, code_hash, email, expires_at, attempts_left)
            VALUES (@token_hash, @code_hash, @email, @expiry, @attempts);
            """, ("@email", address), ("@now", now), ("@token_hash", SHA256.HashData(token)),
            ("@code_hash", DigestCode(token, code)), ("@expiry", expiry), ("@attempts", CodeAttempts));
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
        using var transaction = BeginWrite(connection);
        using var challenge = Command(connection, transaction, """
            SELECT email, code_hash FROM email_challenges
            WHERE token_hash = @hash AND expires_at > @now AND attempts_left > 0;
            """, ("@hash", tokenHash), ("@now", clock.GetUtcNow().ToUnixTimeSeconds()));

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
                UPDATE email_challenges SET attempts_left = attempts_left - 1 WHERE token_hash = @hash;
                DELETE FROM email_challenges WHERE token_hash = @hash AND attempts_left <= 0;
                """, ("@hash", tokenHash));
            attempt.ExecuteNonQuery();
            transaction.Commit();
            return null;
        }

        using var consume = Command(connection, transaction,
            "DELETE FROM email_challenges WHERE token_hash = @hash;", ("@hash", tokenHash));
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
        using var transaction = BeginWrite(connection);
        using var cancel = Command(connection, transaction,
            "DELETE FROM email_challenges WHERE token_hash = @hash;", ("@hash", SHA256.HashData(key)));
        cancel.ExecuteNonQuery();
        transaction.Commit();
    }

    public Member? FindMember(string id)
    {
        using var connection = Open();
        return FindById(connection, null, id);
    }

    public string? SuggestAvailableNickname(string memberId, string? savedCommunityHandle)
    {
        if (LocalNickname.FromForumHandle(savedCommunityHandle) is not { } name)
            return null;

        using var connection = Open();
        return NicknameAvailability(connection, null, memberId, name.Key) is { Available: true } ? name.Display : null;
    }

    private static (string? PreviousKey, bool Available)? NicknameAvailability(
        DbConnection connection, DbTransaction? transaction, string memberId, string key)
    {
        using var current = Command(connection, transaction, """
            SELECT n.nickname_key,
                   CASE WHEN n.nickname_key = @key THEN TRUE
                        WHEN EXISTS (SELECT 1 FROM member_nicknames WHERE nickname_key = @key) THEN FALSE
                        WHEN EXISTS (SELECT 1 FROM community_roster WHERE email = m.email AND nickname_key = @key) THEN TRUE
                        WHEN EXISTS (SELECT 1 FROM community_roster WHERE nickname_key = @key) THEN FALSE
                        ELSE TRUE END
            FROM members AS m
            LEFT JOIN member_nicknames AS n ON n.member_id = m.id WHERE m.id = @id;
            """, ("@id", memberId), ("@key", key));
        using var reader = current.ExecuteReader();
        if (!reader.Read())
            return null;
        return (reader.IsDBNull(0) ? null : reader.GetString(0), reader.GetBoolean(1));
    }

    public NicknameResult SetNickname(string memberId, string? value, bool? followPublicReputationIfUnnamed = null,
        string? expectedCommunityHandle = null)
    {
        if (LocalNickname.Parse(value) is not { } name)
            return NicknameResult.Invalid;

        using var connection = Open();
        using var transaction = BeginWrite(connection);
        if (NicknameAvailability(connection, transaction, memberId, name.Key) is not { } selection)
            return NicknameResult.MemberNotFound;
        if (!selection.Available)
            return NicknameResult.Taken;
        if (selection.PreviousKey is null)
        {
            if (followPublicReputationIfUnnamed is false)
                SetFollow(connection, transaction, memberId, null);
            if (followPublicReputationIfUnnamed is true &&
                !FollowFromOnboarding(connection, transaction, memberId, name.Display, expectedCommunityHandle))
                return NicknameResult.InvalidCommunityHandle;
        }

        using var save = Command(connection, transaction, """
            INSERT INTO member_nicknames (member_id, nickname, nickname_key) VALUES (@id, @name, @key)
            ON CONFLICT(member_id) DO UPDATE SET nickname = excluded.nickname, nickname_key = excluded.nickname_key;
            """, ("@id", memberId), ("@name", name.Display), ("@key", name.Key));
        save.ExecuteNonQuery();
        PublishNickname(connection, transaction, memberId, name.Display);

        if (selection.PreviousKey is { } previousKey && previousKey != name.Key)
        {
            // A late forum import may have found this spelling occupied before its owner renamed.
            using var waiting = Command(connection, transaction, $"""
                SELECT r.email FROM community_roster AS r
                LEFT JOIN member_nicknames AS n ON n.member_id = r.claimed_member_id
                WHERE r.nickname_key = @key AND r.claimed_member_id IS NOT NULL AND n.member_id IS NULL
                ORDER BY {RosterOrder(connection)} LIMIT 1;
                """, ("@key", previousKey));
            if (waiting.ExecuteScalar() is string waitingEmail)
                AttachApprovedProfiles(connection, transaction, waitingEmail);
        }
        transaction.Commit();
        return NicknameResult.Saved;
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
        using var transaction = BeginWrite(connection);
        using var lookup = Command(connection, transaction, MemberQuery +
            " JOIN external_logins AS x ON x.member_id = m.id WHERE x.provider = @provider AND x.subject = @subject;",
            ("@provider", scheme), ("@subject", subject));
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
                SELECT 1 FROM external_logins WHERE member_id = @id AND provider = @provider;
                """, ("@id", signedIn.Id), ("@provider", scheme));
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
            INSERT INTO external_logins (provider, subject, member_id) VALUES (@provider, @subject, @id);
            """, ("@provider", scheme), ("@subject", subject), ("@id", member.Id));
        bind.ExecuteNonQuery();
        transaction.Commit();
        return new(currentMemberId is null ? ExternalLoginStatus.SignedIn : ExternalLoginStatus.Linked, member);
    }

    public int ImportCommunityRoster(IReadOnlyList<CommunityRosterEntry> entries, bool confirmLegacyConsent = false)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var emails = new HashSet<string>(StringComparer.Ordinal);
        var handles = new HashSet<string>(StringComparer.Ordinal);
        var added = 0;
        using var connection = Open();
        using var transaction = BeginWrite(connection);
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
                SELECT email, handle_key FROM community_roster WHERE email = @email OR handle_key = @key;
                """, ("@email", email), ("@key", handleKey));
            bool existing;
            using (var reader = previous.ExecuteReader())
            {
                existing = reader.Read();
                if (existing && (reader.GetString(0) != email || reader.GetString(1) != handleKey))
                    throw new InvalidOperationException($"Roster entry {index + 1} conflicts with an existing record.");
            }
            if (existing)
            {
                // A routine replay must keep the consent terms of an old invitation.
                if (confirmLegacyConsent)
                {
                    using var consent = Command(connection, transaction, """
                        UPDATE community_roster SET auto_link = 1 WHERE email = @email AND auto_link = 0;
                        """, ("@email", email));
                    consent.ExecuteNonQuery();
                }
                continue;
            }

            using var insert = Command(connection, transaction, """
                INSERT INTO community_roster (email, handle, handle_key, nickname_key, auto_link)
                VALUES (@email, @handle, @key, @nickname_key, 1);
                """, ("@email", email), ("@handle", handle), ("@key", handleKey),
                ("@nickname_key", LocalNickname.FromForumHandle(handle)?.Key));
            added += insert.ExecuteNonQuery();
        }
        AttachApprovedProfiles(connection, transaction);
        transaction.Commit();
        return added;
    }

    public CommunityMigration? FindCommunityMigration(string memberId)
    {
        using var connection = Open();
        using var pending = Command(connection, null, """
            SELECT r.handle FROM community_roster AS r JOIN members AS m ON m.email = r.email
            WHERE m.id = @id AND r.claimed_member_id IS NULL AND r.auto_link = 0;
            """, ("@id", memberId));
        return pending.ExecuteScalar() is string handle ? new(handle) : null;
    }

    public string? GetSavedCommunityProfile(string memberId)
    {
        using var connection = Open();
        using var query = Command(connection, null,
            "SELECT handle FROM saved_community_profiles WHERE member_id = @id;", ("@id", memberId));
        return query.ExecuteScalar() as string;
    }

    public void SaveCommunityProfile(string memberId, string? handle)
    {
        if (handle is not null && (handle.Length > 64 || handle.Any(c =>
            char.IsControl(c) || char.GetUnicodeCategory(c) is UnicodeCategory.Format
                or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)))
            throw new ArgumentException("Invalid forum handle.", nameof(handle));

        var value = string.IsNullOrWhiteSpace(handle) ? null : handle.Trim().Normalize();
        if (value is { Length: > 64 })
            throw new ArgumentException("Invalid forum handle.", nameof(handle));
        using var connection = Open();
        using var transaction = BeginWrite(connection);
        var sources = ReadForumSources(connection, transaction, memberId);
        if (value is not null)
            value = sources?.Match(value) ?? value;

        // A verified follow survives bookmark changes. A follow tied only to the old
        // bookmark moves with its replacement, or is withdrawn if it was removed.
        if (sources?.Followed is { } active && CompareForumHandles(active, sources.Verified) != 0 &&
            CompareForumHandles(active, value) != 0)
        {
            var replacement = CompareForumHandles(active, sources.Saved) == 0 && CanImportForumReputation(value)
                ? value : null;
            SetFollow(connection, transaction, memberId, replacement, sources);
        }
        WriteSavedProfile(connection, transaction, memberId, value);
        transaction.Commit();
    }

    private static void WriteSavedProfile(DbConnection connection, DbTransaction transaction,
        string memberId, string? value)
    {
        if (value is null)
        {
            using var remove = Command(connection, transaction,
                "DELETE FROM saved_community_profiles WHERE member_id = @id;", ("@id", memberId));
            remove.ExecuteNonQuery();
            return;
        }

        using var save = Command(connection, transaction, """
            INSERT INTO saved_community_profiles (member_id, handle) VALUES (@id, @handle)
            ON CONFLICT(member_id) DO UPDATE SET handle = excluded.handle;
            """, ("@id", memberId), ("@handle", value));
        save.ExecuteNonQuery();
    }

    public bool ClaimCommunityMigration(string memberId)
    {
        using var connection = Open();
        using var transaction = BeginWrite(connection);
        using var claim = Command(connection, transaction, """
            UPDATE community_roster SET claimed_member_id = @id
            WHERE email = (SELECT email FROM members WHERE id = @id)
              AND ((claimed_member_id IS NULL AND auto_link = 0) OR claimed_member_id = @id)
            RETURNING email;
            """, ("@id", memberId));
        if (claim.ExecuteScalar() is not string email)
            return false;
        AttachApprovedProfiles(connection, transaction, email);
        transaction.Commit();
        return true;
    }

    public IReadOnlyList<string> GetLinkedProviders(string memberId)
    {
        using var connection = Open();
        using var query = Command(connection, null,
            "SELECT provider FROM external_logins WHERE member_id = @id ORDER BY provider;", ("@id", memberId));
        using var reader = query.ExecuteReader();
        var providers = new List<string>();
        while (reader.Read())
            providers.Add(reader.GetString(0));
        return providers;
    }

    private static byte[]? DecodeToken(string? token) =>
        token is { Length: 64 } && token.All(char.IsAsciiHexDigit) ? Convert.FromHexString(token) : null;

    // The browser's protected challenge token supplies the HMAC key. The database holds only its hash.
    private static byte[] DigestCode(byte[] token, string code) =>
        HMACSHA256.HashData(token, Encoding.ASCII.GetBytes(code));

    private static Member? FindByEmail(DbConnection connection, DbTransaction transaction, string email)
    {
        using var query = Command(connection, transaction, MemberQuery + " WHERE m.email = @email;", ("@email", email));
        return ReadMember(query);
    }

    private static Member? FindById(DbConnection connection, DbTransaction? transaction, string id)
    {
        using var query = Command(connection, transaction, MemberQuery + " WHERE m.id = @id;", ("@id", id));
        return ReadMember(query);
    }

    private static Member? ReadMember(DbCommand query)
    {
        using var reader = query.ExecuteReader();
        if (!reader.Read())
            return null;
        return new Member(reader.GetString(0), reader.GetString(1),
            reader.IsDBNull(2) ? null : reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetString(3),
            reader.IsDBNull(4) ? null : reader.GetString(4));
    }

    private static Member CreateMember(DbConnection connection, DbTransaction transaction, string email)
    {
        var id = Guid.NewGuid().ToString("N");
        using var create = Command(connection, transaction,
            "INSERT INTO members (id, email) VALUES (@id, @email);", ("@id", id), ("@email", email));
        create.ExecuteNonQuery();
        CreatePublicProfile(connection, transaction, id, null);
        AttachApprovedProfiles(connection, transaction, email);
        return FindById(connection, transaction, id)!;
    }

    private static void AttachApprovedProfiles(DbConnection connection, DbTransaction transaction, string? email = null)
    {
        // Restrict a member signup to its indexed email; imports and startup repair all eligible rows together.
        var scope = email is null ? "" : " AND r.email = @email";
        using var attach = Command(connection, transaction, $"""
            UPDATE community_roster AS r SET claimed_member_id = m.id
            FROM members AS m
            WHERE r.auto_link = 1 AND r.claimed_member_id IS NULL AND r.email = m.email{scope};
            """);
        using var assignNicknames = Command(connection, transaction, $"""
            INSERT INTO member_nicknames (member_id, nickname, nickname_key)
            SELECT r.claimed_member_id, r.handle, r.nickname_key FROM community_roster AS r
            WHERE r.claimed_member_id IS NOT NULL AND r.nickname_key IS NOT NULL{scope}
                AND NOT EXISTS (SELECT 1 FROM member_nicknames WHERE member_id = r.claimed_member_id)
                AND NOT EXISTS (SELECT 1 FROM member_nicknames WHERE nickname_key = r.nickname_key)
            ORDER BY {RosterOrder(connection)} ON CONFLICT DO NOTHING
            RETURNING member_id, nickname;
            """);
        if (email is not null)
        {
            AddParameter(attach, "@email", email);
            AddParameter(assignNicknames, "@email", email);
        }
        attach.ExecuteNonQuery();
        var assigned = new List<(string MemberId, string Nickname)>();
        using (var reader = assignNicknames.ExecuteReader())
        {
            while (reader.Read())
                assigned.Add((reader.GetString(0), reader.GetString(1)));
        }
        foreach (var member in assigned)
            PublishNickname(connection, transaction, member.MemberId, member.Nickname);
    }

}
