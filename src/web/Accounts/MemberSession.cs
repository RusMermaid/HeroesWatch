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
    string? Subject = null, string? Email = null, string? Token = null, string? LinkGrant = null)
{
    internal DateTimeOffset ExpiresAt { get; init; }
    [JsonIgnore] internal string? Reference { get; init; }
    public override string ToString() => nameof(AccountFlow);
}

public sealed partial class MemberSession : IDisposable
{
    internal const string NoticeKey = "HeroesWatch.AccountNotice";
    private const string SessionClaim = "hw:sid";
    private const string NonceProperty = "hw:flow";
    private const string GuestProviderProperty = "hw:guest-provider";
    private const string GuestPrefix = "g.";
    private const string OwnerProperty = "hw:owner";
    private const string SessionProperty = "hw:session";
    private readonly TimeProvider time;
    private readonly SignInHandoffs handoffs;
    private readonly IWebHostEnvironment environment;
    private readonly AccountStore store;

    public MemberSession(IDataProtectionProvider protection, IWebHostEnvironment environment, AccountStore store,
        TimeProvider? clock = null) : this(environment, store, clock ?? TimeProvider.System,
            new SignInHandoffs(store.DataDirectory, protection, clock ?? TimeProvider.System)) { }

    internal MemberSession(IWebHostEnvironment environment, AccountStore store, TimeProvider time, SignInHandoffs handoffs)
    {
        this.environment = environment;
        this.store = store;
        this.time = time;
        this.handoffs = handoffs;
    }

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
        var (purpose, key) = FlowKey(value);
        var flow = handoffs.Read<AccountFlow>(purpose, key);
        return flow is null ? null : flow with { ExpiresAt = Deadline(key!), Reference = value };
    }

    private static (string Purpose, string? Key) FlowKey(string? reference) =>
        reference?.StartsWith("s.", StringComparison.Ordinal) == true
            ? (SignInHandoffs.ProviderStart, reference[2..]) : (SignInHandoffs.Flow, reference);

    // ReadFlow only calls this after authenticating the purpose-bound server record and deadline.
    private static DateTimeOffset Deadline(string reference) =>
        new(Convert.ToInt64(reference[..16], 16), TimeSpan.Zero);

    internal bool SaveFlow(HttpContext context, AccountFlow flow, DateTimeOffset expiry, AccountFlow? replace = null,
        SignInHandoffs.Claim? admittedProvider = null)
    {
        using var reservation = PrepareFlow(context, flow, expiry, replace, admittedProvider);
        return reservation?.Publish() == true;
    }

    internal PreparedFlow? PrepareFlow(HttpContext context, AccountFlow flow, DateTimeOffset expiry,
        AccountFlow? replace, SignInHandoffs.Claim? admittedProvider = null)
    {
        SignInHandoffs.Claim? previous = null;
        if (replace?.Reference is { } old)
        {
            var (oldPurpose, oldKey) = FlowKey(old);
            previous = handoffs.Hold<AccountFlow>(oldPurpose, oldKey, out _);
            if (previous is null)
                return null;
        }
        try
        {
            var key = handoffs.Save(SignInHandoffs.Flow, flow, expiry, admittedProvider ?? previous);
            if (key is null)
                return null;
            var reservation = new PreparedFlow(this, context, key, expiry, previous);
            previous = null; // The reservation now owns the old proof until delivery succeeds or fails.
            return reservation;
        }
        finally { previous?.Dispose(); }
    }

    internal sealed class PreparedFlow(MemberSession session, HttpContext context, string key,
        DateTimeOffset expiry, SignInHandoffs.Claim? previous) : IDisposable
    {
        private bool published;

        internal bool Publish()
        {
            var remaining = expiry - session.time.GetUtcNow();
            if (published || remaining <= TimeSpan.Zero || (previous is not null && !previous.Consume()))
                return false;
            var name = session.CookieName(context, "Flow");
            if (previous is null)
                session.RemoveFlowReference(context.Request.Cookies[name]);
            context.Response.Cookies.Append(name, key, session.CookieSettings(context, remaining));
            published = true;
            return true;
        }

        public void Dispose()
        {
            if (!published)
                session.handoffs.Remove(SignInHandoffs.Flow, key);
            previous?.Dispose();
        }
    }

    private void RemoveFlowReference(string? reference)
    {
        if (reference?.StartsWith(GuestPrefix, StringComparison.Ordinal) == true)
            handoffs.CloseGuestCallback(reference[GuestPrefix.Length..]);
        else
        {
            var (purpose, key) = FlowKey(reference);
            handoffs.Remove(purpose, key);
        }
    }

    internal void ClearFlow(HttpContext context)
    {
        RemoveFlowReference(context.Request.Cookies[CookieName(context, "Flow")]);
        context.Response.Cookies.Delete(CookieName(context, "Flow"), CookieSettings(context, TimeSpan.Zero));
    }

    internal bool ConsumeFlow(HttpContext context, AccountFlow flow)
    {
        if (flow.Reference?.StartsWith(GuestPrefix, StringComparison.Ordinal) == true)
        {
            if (!handoffs.CloseGuestCallback(flow.Reference[GuestPrefix.Length..]))
                return false;
        }
        else
        {
            var (purpose, key) = FlowKey(flow.Reference);
            if (handoffs.Read<AccountFlow>(purpose, key, consume: true) is null)
                return false;
        }
        context.Response.Cookies.Delete(CookieName(context, "Flow"), CookieSettings(context, TimeSpan.Zero));
        return true;
    }

    internal string? StoreExternal(HttpContext context, ExternalIdentity identity, AuthenticationProperties? properties)
    {
        if (MatchChallenge(context, identity, properties) is not { } flow ||
            handoffs.Save(SignInHandoffs.Provider, identity, flow.ExpiresAt) is not { } reference)
            return null;
        if (flow.Reference?.StartsWith(GuestPrefix, StringComparison.Ordinal) == true &&
            !handoffs.MarkGuestCallback(flow.Reference[GuestPrefix.Length..], flow.ExpiresAt))
        {
            handoffs.Remove(SignInHandoffs.Provider, reference);
            return null;
        }
        return reference;
    }

    internal SignInHandoffs.Claim? TakeExternal(string? reference, out ExternalIdentity? identity)
    {
        var claim = handoffs.Hold(SignInHandoffs.Provider, reference, out identity);
        if (claim?.Consume() == true)
            return claim;
        claim?.Dispose();
        identity = null;
        return null;
    }

    // This quiet period is for the browser; issuance limits in the store also apply across browsers.
    internal bool RecentlyRequested(HttpContext context) =>
        context.Request.Cookies.ContainsKey(CookieName(context, "MailWait"));

    internal void MarkRequest(HttpContext context) =>
        context.Response.Cookies.Append(CookieName(context, "MailWait"), "1", CookieSettings(context, TimeSpan.FromMinutes(1)));

    internal IActionResult ChallengeProvider(HttpContext context, ExternalProvider provider, bool link,
        string? grant = null, DateTimeOffset? proofDeadline = null)
    {
        var issued = DateTimeOffset.FromUnixTimeSeconds(time.GetUtcNow().ToUnixTimeSeconds());
        var expiry = issued + SignInLifetime.Duration;
        if (link)
        {
            if (string.IsNullOrEmpty(grant) || proofDeadline is not { } deadline || deadline <= time.GetUtcNow() ||
                context.User.Identity?.IsAuthenticated != true || MemberId(context.User) is null ||
                SessionId(context.User) is null)
                return new LocalRedirectResult("/account?status=link-code-expired");
            if (deadline < expiry)
                expiry = deadline;
        }
        var properties = new AuthenticationProperties
        {
            RedirectUri = "/login?handler=ExternalComplete",
            IssuedUtc = issued,
            ExpiresUtc = expiry,
            AllowRefresh = false
        };
        var previous = ReadFlow(context);
        if (link)
        {
            var nonce = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
            properties.Items[NonceProperty] = nonce;
            properties.Items[OwnerProperty] = MemberId(context.User);
            properties.Items[SessionProperty] = context.User.FindFirstValue(SessionClaim);
            if (!SaveFlow(context, new AccountFlow(Nonce: nonce, Provider: provider.Scheme, LinkGrant: grant), expiry, previous))
                return new LocalRedirectResult("/account?status=provider-error");
        }
        else
        {
            // Both providers protect these properties in OAuth state. The host-only cookie binds
            // the latest challenge to this browser without reserving any private handoff capacity.
            if (previous is not null && !ConsumeFlow(context, previous))
                return new LocalRedirectResult("/login?error=external");
            if (previous is null)
                RemoveFlowReference(context.Request.Cookies[CookieName(context, "Flow")]);
            var reference = GuestPrefix + SignInHandoffs.NewReference(expiry);
            properties.Items[NonceProperty] = reference;
            properties.Items[GuestProviderProperty] = provider.Scheme;
            context.Response.Cookies.Append(CookieName(context, "Flow"), reference,
                CookieSettings(context, expiry - time.GetUtcNow()));
        }
        if (previous?.Token is { } token)
            store.CancelEmailChallenge(token);
        return new ChallengeResult(provider.Scheme, properties);
    }

    internal AccountFlow? MatchChallenge(HttpContext context, ExternalIdentity identity, AuthenticationProperties? properties)
    {
        if (!SignInLifetime.IsCurrent(properties, time.GetUtcNow()) ||
            !properties!.Items.TryGetValue(NonceProperty, out var nonce) || string.IsNullOrEmpty(nonce))
            return null;
        if (properties.Items.TryGetValue(GuestProviderProperty, out var provider))
        {
            if (IsLink(properties) || provider != identity.Provider || !nonce.StartsWith(GuestPrefix, StringComparison.Ordinal) ||
                context.Request.Cookies[CookieName(context, "Flow")] != nonce)
                return null;
            return new AccountFlow(Nonce: nonce, Provider: provider) { Reference = nonce, ExpiresAt = properties.ExpiresUtc!.Value };
        }
        // Verified linking and pre-upgrade challenges still use their existing single-use files.
        var flow = ReadFlow(context);
        return flow?.Nonce == nonce && flow.Provider == identity.Provider ? flow : null;
    }

    internal static bool IsLink(AuthenticationProperties properties) => properties.Items.ContainsKey(OwnerProperty);

    internal static bool IsLinkOwner(ClaimsPrincipal user, AuthenticationProperties properties)
    {
        return user.Identity?.IsAuthenticated == true && MemberId(user) is { } memberId &&
               user.FindFirstValue(SessionClaim) is { } sessionId &&
               properties.Items.TryGetValue(OwnerProperty, out var owner) && owner == memberId &&
               properties.Items.TryGetValue(SessionProperty, out var session) && session == sessionId;
    }

    private const string RegistryProperty = "hw:registry";
    private static readonly object RevokedSessionKey = new();

    internal static string? SessionId(ClaimsPrincipal user) => user.FindFirstValue(SessionClaim);

    internal static async Task SignInAsync(HttpContext context, Member member)
    {
        var store = context.RequestServices.GetRequiredService<AccountStore>();
        var session = store.CreateMemberSession(member.Id);
        var properties = new AuthenticationProperties
        {
            IsPersistent = true,
            AllowRefresh = false,
            IssuedUtc = session.IssuedAt,
            ExpiresUtc = session.ExpiresAt
        };
        properties.Items[RegistryProperty] = "1";
        await context.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme,
            SessionPrincipal(member.Id, session.Token), properties);
        context.RequestServices.GetService<EmailRequester>()?.MarkReturningMember(context, member.Id);
    }

    private static ClaimsPrincipal SessionPrincipal(string memberId, string token) => new(new ClaimsIdentity(
        [new Claim(ClaimTypes.NameIdentifier, memberId), new Claim(SessionClaim, token)],
        CookieAuthenticationDefaults.AuthenticationScheme));

    internal static void RevokeCurrent(HttpContext context)
    {
        if (context.User.Identity?.AuthenticationType != CookieAuthenticationDefaults.AuthenticationScheme ||
            MemberId(context.User) is not { } memberId || SessionId(context.User) is not { } sessionId ||
            context.Items.ContainsKey(RevokedSessionKey))
            return;

        context.RequestServices.GetRequiredService<AccountStore>().RevokeMemberSession(memberId, sessionId);
        context.Items[RevokedSessionKey] = true;
    }

    internal static void ConfigureCookie(CookieAuthenticationOptions options, bool development)
    {
        options.Cookie.Name = development ? "HeroesWatch.Development.Session" : "__Host-HeroesWatch.Session";
        options.Cookie.Path = "/";
        options.Cookie.HttpOnly = true;
        options.Cookie.IsEssential = true;
        options.Cookie.SameSite = SameSiteMode.Lax;
        options.Cookie.SecurePolicy = development ? CookieSecurePolicy.SameAsRequest : CookieSecurePolicy.Always;
        options.LoginPath = "/login";
        options.AccessDeniedPath = "/login";
        options.ExpireTimeSpan = AccountStore.SessionIdleLifetime;
        // The registry determines the exact renewal deadline, including the original absolute cap.
        options.SlidingExpiration = false;
        options.Events.OnValidatePrincipal = ValidateRegisteredSessionAsync;
        options.Events.OnSigningOut = context =>
        {
            RevokeCurrent(context.HttpContext);
            return Task.CompletedTask;
        };
    }

    private static async Task ValidateRegisteredSessionAsync(CookieValidatePrincipalContext context)
    {
        var properties = context.Properties;
        var marked = properties.Items.TryGetValue(RegistryProperty, out var version);
        var clock = context.Options.TimeProvider!;
        var now = clock.GetUtcNow();
        DateTimeOffset? deadline = null;
        if (context.Principal is { } principal && MemberId(principal) is { } memberId &&
            SessionId(principal) is { } sessionId && (!marked || version == "1") &&
            properties.IssuedUtc is { } issued && issued <= now &&
            properties.ExpiresUtc is { } expires && expires > now && expires - issued <= AccountStore.SessionIdleLifetime)
        {
            var store = context.HttpContext.RequestServices.GetRequiredService<AccountStore>();
            deadline = store.ValidateMemberSession(memberId, sessionId, marked ? null : issued);
        }
        // Validation can cross a whole second while opening the database or waiting on a row.
        // Stamp the renewed ticket after that read, using the same precision as its stored deadline.
        var validatedAt = DateTimeOffset.FromUnixTimeSeconds(clock.GetUtcNow().ToUnixTimeSeconds());
        if (deadline is null || deadline <= validatedAt)
        {
            context.RejectPrincipal();
            await context.HttpContext.SignOutAsync(context.Scheme.Name);
            return;
        }

        var idleDeadline = validatedAt + AccountStore.SessionIdleLifetime;
        if (deadline > idleDeadline)
            deadline = idleDeadline;
        MinimizeSessionClaims(context);
        if (marked && !context.ShouldRenew && properties.ExpiresUtc == deadline)
            return;
        // CookieAuthenticationHandler's automatic refresh re-applies the old ticket length at
        // completion. Issue the exact store deadline so a delayed response cannot extend the cap.
        context.ShouldRenew = false;
        properties.Items[RegistryProperty] = "1";
        properties.IsPersistent = true;
        properties.AllowRefresh = false;
        properties.IssuedUtc = validatedAt;
        properties.ExpiresUtc = deadline;
        await context.HttpContext.SignInAsync(context.Scheme.Name, context.Principal!, properties);
    }

    internal static void MinimizeSessionClaims(CookieValidatePrincipalContext context)
    {
        if (context.Principal is not { } principal || MemberId(principal) is not { } id ||
            SessionId(principal) is not { } token || (principal.Identities.Count() == 1 &&
            principal.Identity?.AuthenticationType == CookieAuthenticationDefaults.AuthenticationScheme &&
            principal.Claims.Count() == 2))
            return;
        // Rebuild legacy tickets using the same minimal claim allowlist as new sessions.
        context.ReplacePrincipal(SessionPrincipal(id, token));
        context.ShouldRenew = true;
    }

    public void Dispose() => handoffs.Dispose();
}
