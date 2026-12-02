namespace HeroesWatch.Web.Accounts;

public enum MemberStatus
{
    Member,
    Founder,
    CoFounder,
    Moderator
}

internal static class MemberStatusNames
{
    public static MemberStatus Parse(string value) => value switch
    {
        "Founder" => MemberStatus.Founder,
        "CoFounder" => MemberStatus.CoFounder,
        "Moderator" => MemberStatus.Moderator,
        _ => MemberStatus.Member
    };

    public static string Label(MemberStatus status) => status switch
    {
        MemberStatus.Founder => "Founder",
        MemberStatus.CoFounder => "Co-founder",
        MemberStatus.Moderator => "Moderator",
        _ => "Member"
    };
}
