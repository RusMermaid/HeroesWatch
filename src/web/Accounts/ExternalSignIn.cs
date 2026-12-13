using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OAuth;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Options;

namespace HeroesWatch.Web.Accounts;

public sealed record ExternalProvider(string Scheme, string DisplayName, string CallbackPath);

public sealed record ExternalIdentity(string Provider, string Subject, string? Email, bool EmailIsAuthoritative)
{
    public override string ToString() => nameof(ExternalIdentity);
}

public sealed class ExternalSignIn(IConfiguration configuration)
{
    public const string CookieScheme = "HeroesWatch.External";

    private const string ProviderClaim = "heroeswatch:external-provider";
    private const string AuthoritativeEmailClaim = "heroeswatch:authoritative-email";
    internal const string HandoffClaim = "heroeswatch:external-handoff";

    internal static IReadOnlyList<ExternalProvider> SupportedProviders { get; } =
        [new("Google", "Google", "/signin-google"), new("Yandex", "Yandex", "/signin-yandex")];

    public IReadOnlyList<ExternalProvider> Providers { get; } = SupportedProviders
        .Where(provider => HasCredentials(configuration, provider.Scheme))
        .ToArray();

    public ExternalProvider? Find(string? scheme) => Providers
        .FirstOrDefault(provider => string.Equals(provider.Scheme, scheme, StringComparison.OrdinalIgnoreCase));

    internal static SignInHandoffs.Claim? TakeIdentity(AuthenticateResult result, MemberSession session,
        out ExternalIdentity? identity)
    {
        if (result.Ticket?.AuthenticationScheme != CookieScheme || result.Principal?.Identity?.IsAuthenticated != true)
        {
            identity = null;
            return null;
        }

        return session.TakeExternal(result.Principal.FindFirstValue(HandoffClaim), out identity);
    }

    internal static ExternalIdentity? ReadProviderIdentity(ClaimsPrincipal? principal)
    {
        if (principal?.Identity?.IsAuthenticated != true)
            return null;
        var provider = principal.FindFirst(ProviderClaim)?.Value;
        var subject = principal.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        if (provider is null || string.IsNullOrWhiteSpace(subject) ||
            !SupportedProviders.Any(entry => entry.Scheme == provider))
        {
            return null;
        }

        var email = principal.FindFirst(ClaimTypes.Email)?.Value;
        return new(provider, subject, email, email is not null && principal.HasClaim(AuthoritativeEmailClaim, "true"));
    }

    internal static bool HasCredentials(IConfiguration configuration, string scheme)
    {
        return !string.IsNullOrWhiteSpace(configuration[$"Authentication:{scheme}:ClientId"]) &&
               !string.IsNullOrWhiteSpace(configuration[$"Authentication:{scheme}:ClientSecret"]);
    }

    internal static void RecordIdentity(OAuthCreatingTicketContext context, string subject, string? email, bool authoritative)
    {
        var identity = context.Identity ?? throw new AuthenticationFailureException("The external identity is missing.");
        identity.AddClaim(new Claim(ProviderClaim, context.Scheme.Name));
        identity.AddClaim(new Claim(ClaimTypes.NameIdentifier, subject));
        if (email is not null)
        {
            identity.AddClaim(new Claim(ClaimTypes.Email, email));
            if (authoritative)
            {
                identity.AddClaim(new Claim(AuthoritativeEmailClaim, "true"));
            }
        }
    }
}

public static class ExternalAuthenticationExtensions
{
    public static AuthenticationBuilder AddHeroesWatchExternalSignIn(this AuthenticationBuilder authentication, IConfiguration configuration)
    {
        // Framework debug messages include the OAuth state and correlation cookie.
        authentication.Services.AddLogging(logging => logging.AddFilter(
            typeof(ExternalOAuthHandler).FullName, LogLevel.Information));

        authentication.AddCookie(ExternalSignIn.CookieScheme, options =>
        {
            options.Cookie.Name = "__Host-HeroesWatch.External";
            options.Cookie.HttpOnly = true;
            options.Cookie.IsEssential = true;
            options.Cookie.Path = "/";
            options.Cookie.SameSite = SameSiteMode.Lax;
            options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
            options.ExpireTimeSpan = SignInLifetime.Duration;
            options.SlidingExpiration = false;
            options.Events.OnSigningIn = context =>
            {
                // Even if provider consent took several minutes, keep the original absolute deadline.
                context.CookieOptions.Expires = context.Properties.ExpiresUtc;
                return Task.CompletedTask;
            };
            options.Events.OnValidatePrincipal = context =>
            {
                if (!SignInLifetime.IsCurrent(context.Properties, context.Options.TimeProvider!.GetUtcNow()))
                    context.RejectPrincipal();
                return Task.CompletedTask;
            };
        });

        foreach (var provider in ExternalSignIn.SupportedProviders)
        {
            if (ExternalSignIn.HasCredentials(configuration, provider.Scheme))
            {
                authentication.AddOAuth<OAuthOptions, ExternalOAuthHandler>(
                    provider.Scheme, provider.DisplayName, options => ConfigureProvider(options, configuration, provider));
            }
        }

        return authentication;
    }

    private static void ConfigureProvider(OAuthOptions options, IConfiguration configuration, ExternalProvider provider)
    {
        var section = configuration.GetSection($"Authentication:{provider.Scheme}");
        options.ClientId = section["ClientId"]!.Trim();
        options.ClientSecret = section["ClientSecret"]!;
        options.SignInScheme = ExternalSignIn.CookieScheme;
        options.CallbackPath = provider.CallbackPath;
        options.UsePkce = true;
        // The site has a single active flow per browser. Make earlier framework correlation
        // cookies visible on the next challenge so repeated starts do not accumulate them.
        options.CorrelationCookie.Path = "/";
        options.SaveTokens = false;
        options.RemoteAuthenticationTimeout = SignInLifetime.Duration;
        options.Backchannel = new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            ConnectTimeout = TimeSpan.FromSeconds(5)
        })
        {
            Timeout = TimeSpan.FromSeconds(15),
            MaxResponseContentBufferSize = 256 * 1024
        };

        if (provider.Scheme == "Google")
        {
            options.AuthorizationEndpoint = "https://accounts.google.com/o/oauth2/v2/auth";
            options.TokenEndpoint = "https://oauth2.googleapis.com/token";
            options.UserInformationEndpoint = "https://openidconnect.googleapis.com/v1/userinfo";
            options.Scope.Add("openid");
            options.Scope.Add("email");
            options.Events.OnCreatingTicket = ReadGoogleIdentityAsync;
        }
        else
        {
            options.AuthorizationEndpoint = "https://oauth.yandex.com/authorize";
            options.TokenEndpoint = "https://oauth.yandex.com/token";
            options.UserInformationEndpoint = "https://login.yandex.ru/info?format=json";
            options.Scope.Add("login:email");
            options.Events.OnCreatingTicket = ReadYandexIdentityAsync;
        }

        options.Events.OnRedirectToAuthorizationEndpoint = context =>
        {
            SetPrivateResponseHeaders(context.Response);
            var correlation = context.Options.CorrelationCookie;
            foreach (var name in context.Request.Cookies.Keys.Where(key => key.StartsWith(correlation.Name!, StringComparison.Ordinal)))
                context.Response.Cookies.Delete(name, correlation.Build(context.HttpContext));
            context.Response.Redirect(context.RedirectUri);
            return Task.CompletedTask;
        };
        options.Events.OnTicketReceived = context =>
        {
            SetPrivateResponseHeaders(context.Response);
            var session = context.HttpContext.RequestServices.GetRequiredService<MemberSession>();
            var identity = ExternalSignIn.ReadProviderIdentity(context.Principal);
            if (!RedirectHttpResult.IsLocalUrl(context.ReturnUri) ||
                identity is null || session.StoreExternal(context.HttpContext, identity, context.Properties) is not { } reference)
            {
                context.HandleResponse();
                context.Response.Redirect("/login?error=external");
                return Task.CompletedTask;
            }

            // The temporary authentication ticket carries a one-use reference to the server-side identity.
            context.Principal = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ExternalSignIn.HandoffClaim, reference)], ExternalSignIn.CookieScheme));
            context.Properties!.IsPersistent = false;
            context.Properties.AllowRefresh = false;
            return Task.CompletedTask;
        };
        options.Events.OnRemoteFailure = context =>
        {
            SetPrivateResponseHeaders(context.Response);
            context.HandleResponse();
            context.Response.Redirect("/login?error=external");
            return Task.CompletedTask;
        };
    }

    private static void SetPrivateResponseHeaders(HttpResponse response)
    {
        response.Headers.CacheControl = "no-store";
        response.Headers["Referrer-Policy"] = "no-referrer";
    }

    private static async Task ReadGoogleIdentityAsync(OAuthCreatingTicketContext context)
    {
        using var profile = await FetchProfileAsync(context, "Bearer");
        var claims = profile.RootElement;
        var subject = ProfileString(claims, "sub", maxLength: 255) ?? throw new AuthenticationFailureException("Google returned no account identity.");
        var email = ProfileString(claims, "email");
        var authoritative = claims.TryGetProperty("email_verified", out var verification) &&
            verification.ValueKind == JsonValueKind.True && email is not null &&
            (email.EndsWith("@gmail.com", StringComparison.OrdinalIgnoreCase) || ProfileString(claims, "hd") is not null);

        ExternalSignIn.RecordIdentity(context, subject, email, authoritative);
    }

    private static async Task ReadYandexIdentityAsync(OAuthCreatingTicketContext context)
    {
        using var profile = await FetchProfileAsync(context, "OAuth");
        var claims = profile.RootElement;
        if (ProfileString(claims, "client_id") != context.Options.ClientId)
        {
            throw new AuthenticationFailureException("Yandex returned an identity for a different application.");
        }

        var subject = ProfileString(claims, "id") ?? throw new AuthenticationFailureException("Yandex returned no account identity.");
        // Yandex documents default_email as a contact address. Mailbox ownership is checked separately.
        ExternalSignIn.RecordIdentity(context, subject, ProfileString(claims, "default_email"), authoritative: false);
    }

    private static async Task<JsonDocument> FetchProfileAsync(OAuthCreatingTicketContext context, string authorizationScheme)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, context.Options.UserInformationEndpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue(authorizationScheme, context.AccessToken);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        using var response = await context.Backchannel.SendAsync(request, context.HttpContext.RequestAborted);
        if (!response.IsSuccessStatusCode)
        {
            throw new AuthenticationFailureException("The identity provider did not return an account profile.");
        }

        using var content = await response.Content.ReadAsStreamAsync(context.HttpContext.RequestAborted);
        return await JsonDocument.ParseAsync(content, cancellationToken: context.HttpContext.RequestAborted);
    }

    private static string? ProfileString(JsonElement claims, string name, int maxLength = 254)
    {
        if (claims.ValueKind != JsonValueKind.Object ||
            !claims.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        var text = value.GetString();
        return string.IsNullOrWhiteSpace(text) || text.Length > maxLength ? null : text;
    }
}

internal sealed class ExternalOAuthHandler(
    IOptionsMonitor<OAuthOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder) : OAuthHandler<OAuthOptions>(options, logger, encoder)
{
    protected override bool ValidateCorrelationId(AuthenticationProperties properties) =>
        base.ValidateCorrelationId(properties) && SignInLifetime.IsCurrent(properties, TimeProvider.GetUtcNow());

    protected override async Task<HandleRequestResult> HandleRemoteAuthenticateAsync()
    {
        try
        {
            var result = await base.HandleRemoteAuthenticateAsync();
            return result.Failure is null
                ? result
                : HandleRequestResult.Fail("The identity provider could not complete sign-in.", result.Properties);
        }
        catch (Exception exception) when (exception is AuthenticationFailureException or HttpRequestException or
                                          OperationCanceledException or JsonException or FormatException or
                                          InvalidOperationException or ArgumentException)
        {
            // The framework logs remote errors. Exclude provider response bodies and sensitive callback values.
            return HandleRequestResult.Fail("The identity provider could not complete sign-in.");
        }
    }
}
