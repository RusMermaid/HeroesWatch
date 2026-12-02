using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;

namespace HeroesWatch.Web.Accounts;

internal sealed record AccountFlow(string? Nonce = null, string? Provider = null,
    string? Subject = null, string? Email = null, string? Token = null)
{
    internal DateTimeOffset ExpiresAt { get; init; }
    [JsonIgnore] internal string? Reference { get; init; }
    public override string ToString() => nameof(AccountFlow);
}

public sealed class MemberSession(IDataProtectionProvider protection, IWebHostEnvironment environment, AccountStore store,
    TimeProvider? clock = null) : IDisposable
{
    internal const string NoticeKey = "HeroesWatch.AccountNotice";
    private const string SessionClaim = "hw:sid";
    private const string NonceProperty = "hw:flow";
    private const string OwnerProperty = "hw:owner";
    private const string SessionProperty = "hw:session";
    private readonly TimeProvider time = clock ?? TimeProvider.System;
    private readonly SignInHandoffs handoffs = new(store.DataDirectory, protection, clock ?? TimeProvider.System);

    internal static string? MemberId(ClaimsPrincipal user) => user.FindFirstValue(ClaimTypes.NameIdentifier);

    internal static Member? CurrentMember(HttpContext context, AccountStore store)
    {
        if (context.User.Identity?.IsAuthenticated != true || MemberId(context.User) is not { } id)
            return null;

        if (!context.Items.TryGetValue(typeof(Member), out var current))
        {
            current = store.FindMember(id);
            context.Items[typeof(Member)] = current;
        }
        return current as Member;
    }

    internal static MemberReputation CurrentReputation(HttpContext context, AccountStore store, Member member,
        bool refresh = false)
    {
        var key = (typeof(MemberReputation), member.Id);
        if (!refresh && context.Items.TryGetValue(key, out var current) && current is MemberReputation reputation)
            return reputation;

        var updated = store.GetReputation(member.Id);
        context.Items[key] = updated;
        return updated;
    }

    private bool LocalDevelopment(HttpContext context) => environment.IsDevelopment() &&
        !context.Request.IsHttps && context.Connection.RemoteIpAddress is { } remote &&
        IPAddress.IsLoopback(remote) && (context.Request.Host.Host is "localhost" or "127.0.0.1" or "[::1]");

    private string CookieName(HttpContext context, string purpose) =>
        (LocalDevelopment(context) ? "HeroesWatch.Dev." : "__Host-HeroesWatch.") + purpose;

    private CookieOptions CookieSettings(HttpContext context, TimeSpan age) => new()
    {
        HttpOnly = true,
        Secure = !LocalDevelopment(context),
        IsEssential = true,
        SameSite = SameSiteMode.Lax,
        Path = "/",
        MaxAge = age
    };

    internal AccountFlow? ReadFlow(HttpContext context)
    {
        if (!context.Request.Cookies.TryGetValue(CookieName(context, "Flow"), out var value))
        {
            return null;
        }
        var flow = handoffs.Read<AccountFlow>(SignInHandoffs.Flow, value);
        return flow is null ? null : flow with { ExpiresAt = Deadline(value), Reference = value };
    }

    // ReadFlow only calls this after authenticating the purpose-bound server record and deadline.
    private static DateTimeOffset Deadline(string reference) =>
        new(Convert.ToInt64(reference[..16], 16), TimeSpan.Zero);

    internal bool SaveFlow(HttpContext context, AccountFlow flow, DateTimeOffset expiry, AccountFlow? replace = null)
    {
        var remaining = expiry - time.GetUtcNow();
        if (remaining <= TimeSpan.Zero || remaining > SignInLifetime.Duration)
        {
            ClearFlow(context);
            return false;
        }
        if (handoffs.Save(SignInHandoffs.Flow, flow, expiry) is not { } reference)
            return false;
        if (replace?.Reference is { } previous)
        {
            if (handoffs.Read<AccountFlow>(SignInHandoffs.Flow, previous, consume: true) is null)
            {
                handoffs.Remove(SignInHandoffs.Flow, reference);
                return false;
            }
        }
        else
        {
            handoffs.Remove(SignInHandoffs.Flow, context.Request.Cookies[CookieName(context, "Flow")]);
        }
        context.Response.Cookies.Append(CookieName(context, "Flow"), reference, CookieSettings(context, remaining));
        return true;
    }

    internal void ClearFlow(HttpContext context)
    {
        handoffs.Remove(SignInHandoffs.Flow, context.Request.Cookies[CookieName(context, "Flow")]);
        context.Response.Cookies.Delete(CookieName(context, "Flow"), CookieSettings(context, TimeSpan.Zero));
    }

    internal bool ConsumeFlow(HttpContext context, AccountFlow flow)
    {
        if (handoffs.Read<AccountFlow>(SignInHandoffs.Flow, flow.Reference, consume: true) is null)
            return false;
        context.Response.Cookies.Delete(CookieName(context, "Flow"), CookieSettings(context, TimeSpan.Zero));
        return true;
    }

    internal string? StoreExternal(ExternalIdentity identity, DateTimeOffset expires) =>
        handoffs.Save(SignInHandoffs.Provider, identity, expires);

    internal ExternalIdentity? ConsumeExternal(string? reference) =>
        handoffs.Read<ExternalIdentity>(SignInHandoffs.Provider, reference, consume: true);

    // This quiet period is for the browser; issuance limits in the store also apply across browsers.
    internal bool RecentlyRequested(HttpContext context) =>
        context.Request.Cookies.ContainsKey(CookieName(context, "MailWait"));

    internal void MarkRequest(HttpContext context) =>
        context.Response.Cookies.Append(CookieName(context, "MailWait"), "1", CookieSettings(context, TimeSpan.FromMinutes(1)));

    internal IActionResult ChallengeProvider(HttpContext context, ExternalProvider provider, bool link)
    {
        var nonce = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        var issued = DateTimeOffset.FromUnixTimeSeconds(time.GetUtcNow().ToUnixTimeSeconds());
        var expiry = issued + SignInLifetime.Duration;
        var properties = new AuthenticationProperties
        {
            RedirectUri = "/login?handler=ExternalComplete",
            IssuedUtc = issued,
            ExpiresUtc = expiry,
            AllowRefresh = false
        };
        properties.Items[NonceProperty] = nonce;
        if (link)
        {
            properties.Items[OwnerProperty] = MemberId(context.User);
            properties.Items[SessionProperty] = context.User.FindFirstValue(SessionClaim);
        }
        if (!SaveFlow(context, new AccountFlow(Nonce: nonce, Provider: provider.Scheme), expiry))
            return new LocalRedirectResult(link ? "/account?status=provider-error" : "/login?error=external");
        return new ChallengeResult(provider.Scheme, properties);
    }

    internal static bool MatchesChallenge(AccountFlow? flow, ExternalIdentity identity, AuthenticationProperties properties)
    {
        return flow is { Nonce: not null } && flow.Provider == identity.Provider &&
               properties.Items.TryGetValue(NonceProperty, out var nonce) && flow.Nonce == nonce;
    }

    internal static bool IsLink(AuthenticationProperties properties) => properties.Items.ContainsKey(OwnerProperty);

    internal static bool IsLinkOwner(ClaimsPrincipal user, AuthenticationProperties properties)
    {
        return user.Identity?.IsAuthenticated == true && MemberId(user) is { } memberId &&
               user.FindFirstValue(SessionClaim) is { } sessionId &&
               properties.Items.TryGetValue(OwnerProperty, out var owner) && owner == memberId &&
               properties.Items.TryGetValue(SessionProperty, out var session) && session == sessionId;
    }

    internal static Task SignInAsync(HttpContext context, Member member)
    {
        var identity = new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, member.Id),
                new Claim(SessionClaim, WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32)))
            ],
            CookieAuthenticationDefaults.AuthenticationScheme);
        return context.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme,
            new ClaimsPrincipal(identity), new AuthenticationProperties { IsPersistent = true });
    }

    internal static void MinimizeSessionClaims(CookieValidatePrincipalContext context)
    {
        if (context.Principal?.Claims.Any(c => c.Type is ClaimTypes.Name or ClaimTypes.Email) != true)
            return;
        // Preserve existing signed-in sessions while renewing pre-upgrade tickets without the email copies.
        var principal = context.Principal.Clone();
        foreach (var identity in principal.Identities)
            foreach (var claim in identity.Claims.Where(c => c.Type is ClaimTypes.Name or ClaimTypes.Email).ToArray())
                identity.RemoveClaim(claim);
        context.ReplacePrincipal(principal);
        context.ShouldRenew = true;
    }

    public void Dispose() => handoffs.Dispose();
}
