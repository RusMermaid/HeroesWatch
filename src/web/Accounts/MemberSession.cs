using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;

namespace HeroesWatch.Web.Accounts;

internal sealed record AccountFlow(string? Nonce = null, string? Provider = null,
    string? Subject = null, string? Email = null, string? Token = null)
{
    // Restored from the protector's authenticated envelope on every request.
    internal DateTimeOffset ExpiresAt { get; init; }
}

public sealed class MemberSession(IDataProtectionProvider protection, IWebHostEnvironment environment, TimeProvider? clock = null)
{
    internal const string NoticeKey = "HeroesWatch.AccountNotice";
    private const string SessionClaim = "hw:sid";
    private const string NonceProperty = "hw:flow";
    private const string OwnerProperty = "hw:owner";
    private const string SessionProperty = "hw:session";
    private readonly TimeProvider time = clock ?? TimeProvider.System;
    private readonly ITimeLimitedDataProtector flowProtector =
        protection.CreateProtector("HeroesWatch.AccountFlow.v2").ToTimeLimitedDataProtector();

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
        try
        {
            var json = flowProtector.Unprotect(value, out var expiry);
            if (expiry <= time.GetUtcNow() || JsonSerializer.Deserialize<AccountFlow>(json) is not { } flow)
                return null;
            return flow with { ExpiresAt = expiry };
        }
        catch (Exception exception) when (exception is CryptographicException or JsonException or FormatException)
        {
            return null;
        }
    }

    internal bool SaveFlow(HttpContext context, AccountFlow flow, DateTimeOffset expiry)
    {
        var remaining = expiry - time.GetUtcNow();
        if (remaining <= TimeSpan.Zero || remaining > SignInLifetime.Duration)
        {
            ClearFlow(context);
            return false;
        }
        var ticket = flowProtector.Protect(JsonSerializer.Serialize(flow), expiry);
        context.Response.Cookies.Append(CookieName(context, "Flow"), ticket, CookieSettings(context, remaining));
        return true;
    }

    internal void ClearFlow(HttpContext context) =>
        context.Response.Cookies.Delete(CookieName(context, "Flow"), CookieSettings(context, TimeSpan.Zero));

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
        SaveFlow(context, new AccountFlow(Nonce: nonce, Provider: provider.Scheme), expiry);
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
                new Claim(ClaimTypes.Name, member.Email),
                new Claim(ClaimTypes.Email, member.Email),
                new Claim(SessionClaim, WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32)))
            ],
            CookieAuthenticationDefaults.AuthenticationScheme);
        return context.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme,
            new ClaimsPrincipal(identity), new AuthenticationProperties { IsPersistent = true });
    }
}
