using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using HeroesWatch.Web.Accounts;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.WebUtilities;
using static HeroesWatch.MemberPostgresChecks.Program;

namespace HeroesWatch.MemberPostgresChecks;

internal static partial class ExternalSignInChecks
{
    private const string YandexClient = "fixture-yandex-client";
    private const string YandexMailbox = "fixture-yandex@example.test";
    private const string YandexSubject = "synthetic-yandex-new-subject";

    private static async Task VerifyYandexAsync(Func<Session> openBrowser, AccountStore store, FixtureState state,
        YandexFixture provider)
    {
        const string scheme = CookieAuthenticationDefaults.AuthenticationScheme;
        var codeFile = Environment.GetEnvironmentVariable("HEROESWATCH_FIXTURE_YANDEX_CODE_FILE")
            ?? throw new InvalidOperationException("The private SMTP fixture is required for Yandex sign-up.");

        // The same subject belongs to the first member at Google and the second at Yandex.
        var known = await CallbackAsync(new { id = FirstSubject, client_id = YandexClient, default_email = FirstEmail }, "/account");
        Check(MemberId(known) == state.SecondId && store.FindMember(state.SecondId)?.Email == SecondEmail &&
              (await known.PageAsync("/account")).QuerySelector($"#main-content a[href='/u/hero/{SecondNickname}']") is not null,
            "A migrated Yandex binding signs in by provider and subject, even when its contact email names another member.");
        var logout = await known.PostRazorAsync("/account", "Logout");
        Check(logout.Location?.OriginalString == "/login" && (await known.SendAsync("/account")).Status == HttpStatusCode.Redirect,
            "Signing out after Yandex authentication ends access to settings.");

        await CallbackAsync(new { id = FirstSubject, default_email = FirstEmail }, null);
        await CallbackAsync(new { id = FirstSubject, client_id = "wrong-client", default_email = FirstEmail }, null);
        await CallbackAsync(new { client_id = YandexClient, default_email = FirstEmail }, null);

        var fresh = await CallbackAsync(new { id = YandexSubject, client_id = YandexClient, default_email = YandexMailbox }, "/login");
        var proof = await fresh.PageAsync("/login");
        Check(MemberId(fresh) is null && proof.QuerySelector("input[name='ConfirmLink']") is not null &&
              !proof.DocumentElement!.OuterHtml.Contains(YandexMailbox, StringComparison.Ordinal) &&
              !proof.DocumentElement.OuterHtml.Contains(YandexSubject, StringComparison.Ordinal),
            "A Yandex contact address needs explicit confirmation and mailbox proof without exposing private claims.");
        var unconfirmed = await fresh.PostRazorAsync("/login", "SendCode");
        Check(unconfirmed.Status == HttpStatusCode.OK && !File.Exists(codeFile),
            "The unconfirmed Yandex identity cannot trigger a code.");
        var send = await fresh.PostRazorAsync("/login", "SendCode", ("ConfirmLink", "true"));
        Check(send.Location?.OriginalString == "/login" && File.Exists(codeFile) && MemberId(fresh) is null &&
              store.SignInExternal("Yandex", YandexSubject, null, emailIsTrusted: false).Status == ExternalLoginStatus.EmailProofRequired,
            "A requested but unredeemed code does not bind the new Yandex subject.");
        var code = await File.ReadAllTextAsync(codeFile);
        var verified = await fresh.PostRazorAsync("/login", "Verify", ("Code", code));
        var joined = MemberId(fresh);
        Check(verified.Location?.OriginalString == "/account" && joined is not null &&
              store.FindMember(joined)?.Email == YandexMailbox && store.GetLinkedProviders(joined).SequenceEqual(["Yandex"]),
            "Redeeming the verified mailbox code creates the member and binds Yandex.");
        var returning = await CallbackAsync(new { id = YandexSubject, client_id = YandexClient, default_email = FirstEmail }, "/account");
        Check(MemberId(returning) == joined && store.FindMember(state.FirstId)?.Email == FirstEmail,
            "A returning Yandex member keeps the original account when the provider contact address changes.");

        static string? MemberId(Session session) =>
            session.ReadTicket(scheme)?.Principal.FindFirstValue(ClaimTypes.NameIdentifier);

        async Task<Session> CallbackAsync(object identity, string? destination)
        {
            var browser = openBrowser();
            var challenge = await browser.PostRazorAsync("/login", "Provider", ("provider", "Yandex"));
            Check(challenge.Status == HttpStatusCode.Redirect && challenge.Location?.Host == "oauth.yandex.com",
                "The real Yandex sign-in produces an authorization challenge.");
            var query = QueryHelpers.ParseQuery(challenge.Location!.Query);
            Check(query.ContainsKey("code_challenge") && query.ContainsKey("state") && query["scope"] == "login:email",
                "Yandex requests only email access with PKCE and correlation.");
            provider.Identity = identity;
            var callback = await browser.SendAsync(QueryHelpers.AddQueryString("/signin-yandex", new Dictionary<string, string?>
            {
                ["code"] = "fixture-yandex-code",
                ["state"] = query["state"].ToString()
            }));
            var ticket = browser.ReadTicket(ExternalSignIn.CookieScheme);
            if (destination is null)
            {
                Check(callback.Location?.OriginalString == "/login?error=external" && ticket is null && MemberId(browser) is null,
                    "A missing subject or missing or mismatched Yandex client ID cannot produce a handoff or session.");
                return browser;
            }
            Check(callback.Location?.OriginalString == "/login?handler=ExternalComplete" && ticket is not null &&
                  ticket.Principal.Claims.Select(claim => claim.Type).SequenceEqual([ExternalSignIn.HandoffClaim]) &&
                  !ticket.Properties.GetTokens().Any(),
                "A valid Yandex callback stores only an opaque handoff in the browser.");
            var completion = await browser.SendAsync(callback.Location!.OriginalString);
            Check(completion.Status == HttpStatusCode.Redirect && completion.Location?.OriginalString == destination,
                "The Yandex callback resolves to the expected member or mailbox proof.");
            return browser;
        }
    }

    private sealed class YandexFixture : HttpMessageHandler
    {
        internal object? Identity { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var address = request.RequestUri?.AbsoluteUri;
            if (address == "https://oauth.yandex.com/token" && request.Method == HttpMethod.Post)
            {
                var form = QueryHelpers.ParseQuery(await request.Content!.ReadAsStringAsync(cancellationToken));
                Check(form["code"] == "fixture-yandex-code" && form["client_id"] == YandexClient && form.ContainsKey("code_verifier"),
                    "The Yandex token exchange sends the expected client, code and PKCE verifier.");
                return new(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new { access_token = "ephemeral-fixture-token", token_type = "bearer" })
                };
            }
            Check(address == "https://login.yandex.ru/info?format=json" && request.Method == HttpMethod.Get &&
                  request.Headers.Authorization is { Scheme: "OAuth", Parameter: "ephemeral-fixture-token" },
                "The Yandex profile request uses the expected authorization scheme and endpoint.");
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(Identity) };
        }
    }
}
