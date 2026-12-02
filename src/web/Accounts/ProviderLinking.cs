using System.Data.Common;

namespace HeroesWatch.Web.Accounts;

public sealed partial class AccountStore
{
    public ExternalLoginResult SignInExternal(string provider, string subject, string? email, bool emailIsTrusted)
    {
        if (ProviderForSubject(provider, subject) is not { } scheme)
            return new(ExternalLoginStatus.Conflict);
        using var connection = Open();
        using var transaction = BeginWrite(connection);
        var owner = FindExternalOwner(connection, transaction, scheme, subject);
        if (owner is not null)
            return new(ExternalLoginStatus.SignedIn, owner);

        var address = NormalizeEmail(email);
        if (!emailIsTrusted || address is null || FindByEmail(connection, transaction, address) is not null)
            return new(ExternalLoginStatus.EmailProofRequired);

        var member = CreateMember(connection, transaction, address);
        InsertExternal(connection, transaction, member.Id, scheme, subject);
        transaction.Commit();
        return new(ExternalLoginStatus.SignedIn, member);
    }

    // The protected pending flow supplies the candidate subject and expected address. The mailbox
    // proof, binding, and any security notice commit together under the member-store write lock.
    internal ExternalLoginResult? CompleteExternalMailboxSignIn(string token, string code, string expectedEmail,
        string provider, string subject)
    {
        if (ProviderForSubject(provider, subject) is not { } scheme)
            return null;
        using var connection = Open();
        using var transaction = BeginWrite(connection);
        var address = RedeemEmailCode(connection, transaction, token, code);
        if (address is null || address != NormalizeEmail(expectedEmail))
        {
            transaction.Commit(); // Includes wrong-code attempt accounting.
            return null;
        }
        var existing = FindByEmail(connection, transaction, address);
        var member = existing ?? CreateMember(connection, transaction, address);
        var result = BindToMember(connection, transaction, member, scheme, subject, notify: existing is not null);
        transaction.Commit();
        // A valid email code signs the member in even if this supplemental provider is already taken.
        return result with { Member = member };
    }

    internal bool ConfirmProviderLinkMailbox(string memberId, string token, string code)
    {
        using var connection = Open();
        using var transaction = BeginWrite(connection);
        var address = RedeemEmailCode(connection, transaction, token, code);
        var matches = address is not null && FindByEmail(connection, transaction, address)?.Id == memberId;
        transaction.Commit();
        return matches;
    }

    internal ExternalLoginResult LinkExternalForSession(string memberId, string sessionId, string grant,
        string provider, string subject)
    {
        if (ProviderForSubject(provider, subject) is not { } scheme)
            return new(ExternalLoginStatus.Conflict);

        using var connection = Open();
        using var transaction = BeginWrite(connection);
        if (!ConsumeProviderLinkGrant(connection, transaction, memberId, sessionId, scheme, grant) ||
            FindById(connection, transaction, memberId) is not { } member)
            return new(ExternalLoginStatus.Conflict);

        var result = BindToMember(connection, transaction, member, scheme, subject, notify: true);
        transaction.Commit(); // An occupied slot also consumes this one-use grant.
        return result;
    }

    private ExternalLoginResult BindToMember(DbConnection connection, DbTransaction transaction, Member member,
        string scheme, string subject, bool notify)
    {
        var owner = FindExternalOwner(connection, transaction, scheme, subject);
        if (owner is not null)
            return owner.Id == member.Id ? new(ExternalLoginStatus.Linked, member) : new(ExternalLoginStatus.Conflict);
        using var occupied = Command(connection, transaction,
            "SELECT 1 FROM external_logins WHERE member_id = @id AND provider = @provider;",
            ("@id", member.Id), ("@provider", scheme));
        if (occupied.ExecuteScalar() is not null)
            return new(ExternalLoginStatus.Conflict);

        InsertExternal(connection, transaction, member.Id, scheme, subject);
        if (notify)
            EnqueueProviderLinked(connection, transaction, member.Id, scheme);
        return new(ExternalLoginStatus.Linked, member);
    }

    private static void InsertExternal(DbConnection connection, DbTransaction transaction, string memberId,
        string scheme, string subject)
    {
        using var insert = Command(connection, transaction,
            "INSERT INTO external_logins (provider, subject, member_id) VALUES (@provider, @subject, @id);",
            ("@provider", scheme), ("@subject", subject), ("@id", memberId));
        insert.ExecuteNonQuery();
    }

    private static Member? FindExternalOwner(DbConnection connection, DbTransaction transaction,
        string scheme, string subject)
    {
        using var lookup = Command(connection, transaction, MemberQuery +
            " JOIN external_logins AS x ON x.member_id = m.id WHERE x.provider = @provider AND x.subject = @subject;",
            ("@provider", scheme), ("@subject", subject));
        return ReadMember(lookup);
    }

    private static string? ProviderForSubject(string provider, string subject) =>
        string.IsNullOrWhiteSpace(subject) || subject.Length > 255 || subject.Any(char.IsControl) ? null :
            provider?.ToUpperInvariant() switch { "GOOGLE" => "Google", "YANDEX" => "Yandex", _ => null };
}
