using System.Net;
using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;

namespace HeroesWatch.Web.Accounts;

// These cookies are admission hints only. Neither cookie signs a member in or bypasses mailbox verification.
public sealed class EmailRequester(IDataProtectionProvider protection, IWebHostEnvironment environment, TimeProvider clock)
{
    private static readonly TimeSpan RequesterLifetime = TimeSpan.FromHours(2);
    private static readonly TimeSpan ReturningLifetime = TimeSpan.FromDays(7);
    private const string BudgetCookie = "EmailRequester";
    private const string ReturningCookie = "EmailReturning";
    private readonly ITimeLimitedDataProtector budget = protection.CreateProtector("HeroesWatch.EmailRequester.v1")
        .ToTimeLimitedDataProtector();
    private readonly ITimeLimitedDataProtector returning = protection.CreateProtector("HeroesWatch.EmailReturning.v1")
        .ToTimeLimitedDataProtector();

    internal string Start(HttpContext context)
    {
        // The current TLS proxy supplies a loopback peer. Never read unvalidated forwarded IP headers.
        if (context.Items.TryGetValue(typeof(EmailRequester), out var cached) && cached is string key)
            return key;

        var name = CookieName(context, BudgetCookie);
        var opaque = Read(context, name, budget);
        if (!IsKey(opaque))
        {
            opaque = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
            Append(context, name, opaque, budget, RequesterLifetime);
        }

        var hashed = Convert.ToHexStringLower(SHA256.HashData(Convert.FromHexString(opaque!)));
        context.Items[typeof(EmailRequester)] = hashed;
        return hashed;
    }

    internal string? ReturningMemberId(HttpContext context) =>
        Read(context, CookieName(context, ReturningCookie), returning) is { } member &&
        Guid.TryParseExact(member, "N", out _) ? member : null;

    internal void MarkReturningMember(HttpContext context, string memberId)
    {
        _ = Start(context);
        Append(context, CookieName(context, ReturningCookie), memberId, returning, ReturningLifetime);
    }

    internal static bool IsKey(string? key) =>
        key is { Length: 64 } && key.All(c => char.IsAsciiDigit(c) || c is >= 'a' and <= 'f');

    private string? Read(HttpContext context, string name, ITimeLimitedDataProtector protector)
    {
        if (context.Request.Cookies[name] is not { Length: > 0 and <= 512 } payload)
            return null;
        try
        {
            var value = protector.Unprotect(payload, out var expires);
            return clock.GetUtcNow() < expires ? value : null;
        }
        catch (Exception error) when (error is CryptographicException or FormatException)
        {
            return null;
        }
    }

    private void Append(HttpContext context, string name, string value, ITimeLimitedDataProtector protector, TimeSpan life)
    {
        context.Response.Cookies.Append(name, protector.Protect(value, clock.GetUtcNow() + life), new CookieOptions
        {
            HttpOnly = true,
            Secure = !LocalDevelopment(context),
            IsEssential = true,
            SameSite = SameSiteMode.Lax,
            Path = "/",
            MaxAge = life
        });
    }

    private string CookieName(HttpContext context, string cookie) =>
        (LocalDevelopment(context) ? "HeroesWatch.Dev." : "__Host-HeroesWatch.") + cookie;

    private bool LocalDevelopment(HttpContext context) => environment.IsDevelopment() &&
        !context.Request.IsHttps && context.Connection.RemoteIpAddress is { } remote &&
        IPAddress.IsLoopback(remote) && (context.Request.Host.Host is "localhost" or "127.0.0.1" or "[::1]");
}
