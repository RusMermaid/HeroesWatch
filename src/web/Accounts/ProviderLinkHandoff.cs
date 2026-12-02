namespace HeroesWatch.Web.Accounts;

internal sealed record ProviderLinkChallenge(string MemberId, string SessionId, string Provider,
    string CodeToken, DateTimeOffset ExpiresAt)
{
    public override string ToString() => nameof(ProviderLinkChallenge);
}

public sealed partial class MemberSession
{
    private const string LinkMailPurpose = "provider-link-mail";
    private const string LinkMailCookie = "LinkMail";

    internal ProviderLinkChallenge? PendingProviderLink(HttpContext context)
    {
        var reference = context.Request.Cookies[CookieName(context, LinkMailCookie)];
        var proof = handoffs.Read<ProviderLinkChallenge>(LinkMailPurpose, reference);
        return IsCurrentLink(context, proof) ? proof : null;
    }

    private static bool IsCurrentLink(HttpContext context, ProviderLinkChallenge? proof) =>
        proof is not null && context.User.Identity?.IsAuthenticated == true &&
        proof.MemberId == MemberId(context.User) && proof.SessionId == SessionId(context.User);

    internal async Task<bool> SendProviderLinkCodeAsync(HttpContext context, Member member, string provider,
        string requesterKey, SignInMail mail, CancellationToken cancellationToken)
    {
        if (member.Id != MemberId(context.User) || SessionId(context.User) is not { } sid ||
            !mail.IsConfigured || RecentlyRequested(context))
            return false;

        var challenge = store.StartEmailChallenge(member.Email, requesterKey: requesterKey,
            stepUpAccountId: member.Id, stepUpSessionId: sid);
        if (challenge is null)
            return false;
        var proof = new ProviderLinkChallenge(member.Id, sid, provider, challenge.Token, challenge.ExpiresAt);
        string? reference = null;
        var published = false;
        try
        {
            reference = handoffs.Save(LinkMailPurpose, proof, challenge.ExpiresAt);
            if (reference is null)
                return false;
            MarkRequest(context);
            if (!await mail.TrySendLinkCodeAsync(member.Email, provider, challenge.Code, cancellationToken))
                return false;
            var remaining = challenge.ExpiresAt - time.GetUtcNow();
            if (remaining <= TimeSpan.Zero)
                return false;
            context.Response.Cookies.Append(CookieName(context, LinkMailCookie), reference,
                CookieSettings(context, remaining));
            published = true;
            return true;
        }
        finally
        {
            if (!published)
            {
                handoffs.Remove(LinkMailPurpose, reference);
                store.CancelEmailChallenge(challenge.Token);
            }
        }
    }

    internal string? ConfirmProviderLink(HttpContext context, string? code, out ProviderLinkChallenge? proof)
    {
        var cookie = CookieName(context, LinkMailCookie);
        using var held = handoffs.Hold<ProviderLinkChallenge>(LinkMailPurpose, context.Request.Cookies[cookie], out proof);
        if (held is null || proof is null || !IsCurrentLink(context, proof))
        {
            proof = null;
            return null;
        }
        if (code is not { Length: 8 } || !code.All(char.IsAsciiDigit) ||
            !store.ConfirmProviderLinkMailbox(proof.MemberId, proof.CodeToken, code))
            return null; // A wrong attempt keeps the previous proof available within its original deadline.

        var grant = held.Consume()
            ? store.GrantProviderLink(proof.MemberId, proof.SessionId, proof.Provider, proof.ExpiresAt)
            : null;
        context.Response.Cookies.Delete(cookie, CookieSettings(context, TimeSpan.Zero));
        if (grant is null)
            proof = null;
        return grant;
    }

    internal void CancelProviderLink(HttpContext context)
    {
        var cookie = CookieName(context, LinkMailCookie);
        if (PendingProviderLink(context) is { } pending)
        {
            handoffs.Remove(LinkMailPurpose, context.Request.Cookies[cookie]);
            store.CancelEmailChallenge(pending.CodeToken);
        }
        context.Response.Cookies.Delete(cookie, CookieSettings(context, TimeSpan.Zero));
    }
}
