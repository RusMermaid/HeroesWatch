namespace HeroesWatch.Web.Accounts;

public sealed record Member(string Id, string Email, string? CommunityHandle, string? Nickname = null,
    string? PublicHandle = null);

public enum NicknameResult
{
    Saved,
    Invalid,
    Taken,
    MemberNotFound,
    InvalidCommunityHandle,
    ReservedPublicAddress
}

public sealed record CommunityRosterEntry(string Email, string Handle);

internal sealed record AccountConnections(string? PendingInvitation, string? PrivateShortcut,
    IReadOnlyList<string> LinkedProviders);

public sealed record EmailChallenge(string Token, string Code, string Email, DateTimeOffset ExpiresAt)
{
    public override string ToString() => nameof(EmailChallenge);
}

public enum ExternalLoginStatus
{
    SignedIn,
    Linked,
    EmailProofRequired,
    Conflict
}

public sealed record ExternalLoginResult(ExternalLoginStatus Status, Member? Member = null);
