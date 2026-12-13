using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using HeroesWatch.Web.Accounts;
using HeroesWatch.Web.Pages;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OAuth;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Options;
using static HeroesWatch.MemberPostgresChecks.Program;

namespace HeroesWatch.MemberPostgresChecks;

internal static partial class ExternalSignInChecks
{
    private const string QueueSubject = "synthetic-google-subject-queue";
    private const string QueueEmail = "fixture-background@example.test";
    private const string HiddenSource = "Never Public Forum Fixture";

    internal static async Task RunAsync(AccountStore store, string directory, FixtureState state, RehearsalClock clock)
    {
        var queueMember = SignIn(store, QueueSubject, QueueEmail);
        store.SetNickname(queueMember.Id, "QuietSage");
        store.SaveCommunityProfile(queueMember.Id, HiddenSource);

        using var provider = new GoogleFixture();
        using var googleChannel = new HttpClient(provider);
        using var yandexProvider = new YandexFixture();
        using var yandex = new HttpClient(yandexProvider);
        using var forum = new ForumFixture();
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ApplicationName = typeof(AccountModel).Assembly.GetName().Name,
            ContentRootPath = directory,
            EnvironmentName = "Development"
        });
        builder.Configuration.Sources.Clear();
        var settings = new Dictionary<string, string?>
        {
            ["Authentication:Google:ClientId"] = "fixture-client",
            ["Authentication:Google:ClientSecret"] = "fixture-credential",
            ["Authentication:Yandex:ClientId"] = "fixture-yandex-client",
            ["Authentication:Yandex:ClientSecret"] = "fixture-yandex-credential"
        };
        foreach (var name in new[] { "Host", "Port", "FromAddress", "Username", "Password" })
            settings[$"Accounts:Mail:{name}"] = Environment.GetEnvironmentVariable($"Accounts__Mail__{name}");
        builder.Configuration.AddInMemoryCollection(settings);
        builder.Logging.ClearProviders();
        builder.WebHost.UseTestServer();
        builder.Services.AddDataProtection().SetApplicationName("HeroesWatch.GoogleRehearsal")
            .PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(directory, "fixture-google-keys")));
        builder.Services.AddSingleton(store);
        builder.Services.AddSingleton<TimeProvider>(clock);
        builder.Services.AddSingleton(new CommunityReputationReader(forum, clock));
        builder.Services.AddSingleton<CommunityReputationRefreshQueue>();
        builder.Services.AddHostedService(services => services.GetRequiredService<CommunityReputationRefreshQueue>());
        builder.Services.AddSingleton<MemberSession>();
        builder.Services.AddSingleton<EmailRequester>();
        builder.Services.AddSingleton<SignInMail>();
        builder.Services.AddSingleton<ExternalSignIn>();
        builder.Services.AddPublicAssetCompression();
        builder.Services.AddRequestAdmission();
        builder.Services.AddRazorPages();
        builder.Services.AddAuthorization();
        builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
            .AddCookie(options =>
            {
                MemberSession.ConfigureCookie(options, development: true);
                options.TimeProvider = clock;
            })
            .AddHeroesWatchExternalSignIn(builder.Configuration);
        builder.Services.PostConfigure<CookieAuthenticationOptions>(ExternalSignIn.CookieScheme,
            options => options.TimeProvider = clock);
        builder.Services.PostConfigure<OAuthOptions>("Google", options =>
        {
            options.Backchannel = googleChannel;
            options.TimeProvider = clock;
        });
        builder.Services.PostConfigure<OAuthOptions>("Yandex", options =>
        {
            options.Backchannel = yandex;
            options.TimeProvider = clock;
        });
        await using var app = builder.Build();
        global::Program.ConfigurePipeline(app);

        var mailbox = store.StartEmailChallenge(LinkEmail)
            ?? throw new InvalidOperationException("The synthetic link owner requires a verified mailbox.");
        var linkingMember = store.ConsumeEmailChallenge(mailbox.Token, mailbox.Code)
            ?? throw new InvalidOperationException("Could not create the synthetic link owner.");
        clock.Advance(TimeSpan.FromSeconds(61));
        app.MapPost("/fixture/link-owner", async (HttpContext context) =>
        {
            await MemberSession.SignInAsync(context, linkingMember);
            return Results.NoContent();
        });
        await app.StartAsync();
        using var client = app.GetTestClient();
        client.BaseAddress = new Uri("https://heroeswatch.example.test");
        var cookieOptions = app.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>();
        Session OpenBrowser() => new(client, cookieOptions);
        var anonymous = OpenBrowser();
        var firstGuest = await anonymous.PageAsync($"/u/hero/{FirstNickname}");
        VerifyPublic(firstGuest, FirstNickname, "-2 QP", 4, founderBadge: true, owner: false);
        VerifyPublic(await anonymous.PageAsync($"/u/hero/{SecondNickname}"), SecondNickname, "4 QP", 3, false, false);
        Check((await anonymous.SendAsync("/account")).Status == HttpStatusCode.Redirect,
            "Anonymous requests cannot open Account settings.");
        Check(forum.Calls == 0, "Public profile reads do not queue external requests.");

        var first = OpenBrowser();
        await CompleteGoogleAsync(first, provider, FirstSubject, "changed-mail@example.test", verified: true,
            entry: "/login", handler: "Provider", expectedLocation: "/account");
        var ticket = first.ReadTicket(CookieAuthenticationDefaults.AuthenticationScheme);
        Check(ticket is not null && ticket.Principal.FindFirstValue(ClaimTypes.NameIdentifier) == state.FirstId &&
              ticket.Principal.FindFirst(ClaimTypes.Email) is null &&
              !ticket.Principal.Claims.Any(claim => claim.Value == FirstEmail || claim.Value == FirstSubject),
            "The member cookie carries the local ID and no private email or provider subject.");
        var firstSettings = await first.PageAsync("/account");
        Check(firstSettings.QuerySelector($"#main-content a[href='/u/hero/{FirstNickname}']") is not null &&
              !firstSettings.DocumentElement!.OuterHtml.Contains(FirstEmail, StringComparison.Ordinal) &&
              !firstSettings.DocumentElement!.OuterHtml.Contains("changed-mail@example.test", StringComparison.Ordinal),
              "A migrated provider binding signs in using the stable subject even after the claimed email changes.");
        VerifyPublic(await first.PageAsync($"/u/hero/{FirstNickname}"), FirstNickname, "-2 QP", 4, true, true);
        VerifyPublic(await first.PageAsync($"/u/hero/{SecondNickname}"), SecondNickname, "4 QP", 3, false, false);
        await VerifyLinkProviderAsync(OpenBrowser(), OpenBrowser(), first, provider, store, linkingMember, clock);
        Check(store.FindMember(state.SecondId)?.Email == SecondEmail,
            "A signed-in account cannot take another member's existing Google binding.");

        // A verified Workspace claim naming an existing mailbox still requires mailbox proof.
        var unrecognized = OpenBrowser();
        await CompleteGoogleAsync(unrecognized, provider, "synthetic-other-subject", FirstEmail, verified: true,
            entry: "/login", handler: "Provider", expectedLocation: "/login");
        Check((await unrecognized.SendAsync("/account")).Status == HttpStatusCode.Redirect,
            "A previously unknown Google subject cannot sign into an existing account using the email claim alone.");
        var unverified = OpenBrowser();
        await CompleteGoogleAsync(unverified, provider, "synthetic-unverified-subject", "unverified@example.test",
            verified: false, entry: "/login", handler: "Provider", expectedLocation: "/login");
        Check((await unverified.SendAsync("/account")).Status == HttpStatusCode.Redirect,
            "An unverified Google claim cannot create a signed-in member.");
        var fresh = OpenBrowser();
        await CompleteGoogleAsync(fresh, provider, "synthetic-fresh-google-subject", "fresh-google@example.test",
            verified: true, entry: "/login", handler: "Provider", expectedLocation: "/account");
        var joined = store.SignInExternal("Google", "synthetic-fresh-google-subject", null, emailIsTrusted: false);
        Check(joined is { Status: ExternalLoginStatus.SignedIn, Member.Email: "fresh-google@example.test" } &&
              (await fresh.PageAsync("/account")).QuerySelector("#main-content a[href^='/u/hero/']") is not null,
            "A new authoritative Google subject can join the member database.");

        await VerifyGoogleClaimsAsync(OpenBrowser, provider, store);

        var background = OpenBrowser();
        await CompleteGoogleAsync(background, provider, QueueSubject, QueueEmail, verified: true, entry: "/login",
            handler: "Provider", expectedLocation: "/account");
        await background.PageAsync("/account");
        Check(forum.Calls == 0 && store.GetReputation(queueMember.Id) is { FollowedHandle: null, HasFollowDecision: false },
            "PostgreSQL account settings never subscribe to or check a private bookmark on GET.");
        try
        {
            var selected = await background.PostRazorAsync("/account", "FollowReputation", ("handle", HiddenSource));
            Check(selected.Status == HttpStatusCode.Redirect,
                "A private bookmark can be followed with an authenticated, antiforgery-protected POST.");
            var waiting = background.PageAsync("/account");
            await forum.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await waiting.WaitAsync(TimeSpan.FromSeconds(3));
            var ordinary = await anonymous.PageAsync("/u/hero/QuietSage");
            Check(ordinary.QuerySelector("#forum-reputation")?.TextContent.Contains("Not linked", StringComparison.Ordinal) == true &&
                  !ordinary.DocumentElement!.OuterHtml.Contains(HiddenSource, StringComparison.Ordinal) && forum.Calls == 1,
                "The private forum lookup is independent of the guest profile and does not block Account settings.");
        }
        finally
        {
            forum.Reply.TrySetResult();
        }
        var queue = app.Services.GetRequiredService<CommunityReputationRefreshQueue>();
        await queue.WaitForPendingAsync(queueMember.Id).WaitAsync(TimeSpan.FromSeconds(10));
        Check(store.GetReputation(queueMember.Id).Forum is { Handle: HiddenSource, QualityPoints: 42, RedStars: 2 } &&
              store.GetPublicProfileForMember(queueMember.Id)?.ForumReading is null,
              "The background worker writes a private PostgreSQL snapshot without publishing it.");
        await VerifyYandexAsync(OpenBrowser, store, state, yandexProvider);
        await app.StopAsync();
    }

    private static void VerifyPublic(IDocument page, string name, string points, int stars, bool founderBadge, bool owner)
    {
        var main = page.QuerySelector("#main-content")!;
        var html = page.DocumentElement!.OuterHtml;
        Check(main.QuerySelector("h1")?.TextContent.Trim() == name &&
            main.QuerySelector("#forum-reputation .forum-reputation-points")?.TextContent.Trim() == points &&
            main.QuerySelectorAll("#forum-reputation .reputation-star").Length == stars &&
            main.QuerySelector("#news-reputation .news-reputation-value")?.TextContent.Trim() == "0" &&
            main.QuerySelector("#member-status")?.TextContent.Trim() == "Founder" &&
            main.QuerySelectorAll("#founder-badge .reputation-star").Length == (founderBadge ? 5 : 0) &&
            main.QuerySelectorAll("a[href='/account']").Length == (owner ? 1 : 0),
            "The two migrated founders still show independent reputation and only the designated numeric badge.");
        Check(!html.Contains(FirstEmail, StringComparison.Ordinal) && !html.Contains(SecondEmail, StringComparison.Ordinal) &&
            !html.Contains(FirstSubject, StringComparison.Ordinal) && !html.Contains(SecondSubject, StringComparison.Ordinal) &&
            !html.Contains(PrivateForum, StringComparison.Ordinal) && main.QuerySelector("form,input,button") is null,
            "A public profile discloses no private email, provider subject, shortcut or settings control.");
    }

    private static async Task VerifyLinkProviderAsync(Session owner, Session anotherSession, Session anotherMember,
        GoogleFixture provider, AccountStore store, Member member, RehearsalClock clock)
    {
        const string settings = "/account";
        const string confirmHandler = "ConfirmProviderLink";
        var codeFile = Environment.GetEnvironmentVariable("HEROESWATCH_FIXTURE_PROVIDER_LINK_CODE_FILE")
            ?? throw new InvalidOperationException("The private SMTP fixture is required for provider-link coverage.");
        foreach (var browser in new[] { owner, anotherSession })
            Check((await browser.SendAsync("/fixture/link-owner", new FormUrlEncodedContent([]))).Status ==
                HttpStatusCode.NoContent, "The synthetic member has two independent registered sessions.");

        Check(!IsOAuth(await owner.PostRazorAsync(settings, confirmHandler, ("LinkCode", "00000000"))),
            "A signed-in session without a new mailbox proof cannot challenge an added provider.");
        await RequestCode();
        var stale = await File.ReadAllTextAsync(codeFile);
        foreach (var browser in new[] { anotherSession, anotherMember })
            Check(!IsOAuth(await browser.PostRazorAsync(settings, confirmHandler, ("LinkCode", stale))),
                "The existing-method proof cannot be used by another session or member.");
        clock.Advance(TimeSpan.FromMinutes(5).Add(TimeSpan.FromSeconds(1)));
        Check(!IsOAuth(await owner.PostRazorAsync(settings, confirmHandler, ("LinkCode", stale))),
            "Mailbox proof expires five minutes from issuance.");

        owner.ExpireMailWaitCookie();
        await RequestCode();
        var valid = await File.ReadAllTextAsync(codeFile);
        var authorized = await owner.PostRazorAsync(settings, confirmHandler, ("LinkCode", valid), ("provider", "Yandex"));
        Check(authorized.Status == HttpStatusCode.Redirect && authorized.Location?.Host == "accounts.google.com",
            "A valid code authorizes the recorded provider only, regardless of a provider value posted at confirmation.");
        // A mailbox grant cannot be reused or redirected to another account. This separate store check
        // exercises the atomic binding guard as well as the Account route's cookie isolation above.
        var isolated = store.CreateMemberSession(member.Id);
        var grant = store.GrantProviderLink(member.Id, isolated.Token, "Google", clock.GetUtcNow().AddMinutes(4))!;
        Check(grant is not null &&
              store.LinkExternalForSession(member.Id, isolated.Token, grant, "Yandex", "synthetic-unrelated-subject")
                  .Status != ExternalLoginStatus.Linked,
            "The persisted proof is bound to the exact provider.");
        await FinishGoogleAsync(owner, provider, authorized.Location!, LinkSubject, "provider-address@example.test",
            verified: true, expectedLocation: settings);
        Check(!IsOAuth(await owner.PostRazorAsync(settings, confirmHandler, ("LinkCode", valid))),
            "A completed mailbox proof cannot authorize a second provider challenge.");
        Check(store.SignInExternal("Google", LinkSubject, "changed-provider@example.test", emailIsTrusted: false)
                .Member?.Id == member.Id &&
              store.GetLinkedProviders(member.Id).SequenceEqual(["Google"]),
            "Exactly the verified member gained the intended provider, usable by its stable subject.");

        // Use a genuinely fresh proof to attempt a provider already owned by the test peer.
        var conflictSession = store.CreateMemberSession(member.Id);
        var conflictGrant = store.GrantProviderLink(member.Id, conflictSession.Token, "Google", clock.GetUtcNow().AddMinutes(4))!;
        Check(conflictGrant is not null &&
              store.LinkExternalForSession(member.Id, conflictSession.Token, conflictGrant, "Google", SecondSubject)
                  .Status != ExternalLoginStatus.Linked &&
              store.SignInExternal("Google", SecondSubject, null, emailIsTrusted: false).Member?.Email == SecondEmail,
            "A valid proof still cannot overwrite a provider subject held by another member.");
        var duplicateGrant = store.GrantProviderLink(member.Id, isolated.Token, "Google", clock.GetUtcNow().AddMinutes(4))!;
        Check(duplicateGrant is not null &&
              store.LinkExternalForSession(member.Id, isolated.Token, duplicateGrant, "Google", LinkSubject)
                  .Status == ExternalLoginStatus.Linked &&
              store.LinkExternalForSession(member.Id, isolated.Token, duplicateGrant, "Google", LinkSubject)
                  .Status != ExternalLoginStatus.Linked,
            "An idempotent binding consumes its fresh proof once and generates no added-method event.");

        var retiredSession = store.CreateMemberSession(member.Id);
        var pendingGrant = store.GrantProviderLink(member.Id, retiredSession.Token, "Yandex", clock.GetUtcNow().AddMinutes(4))!;
        store.RevokeMemberSession(member.Id, retiredSession.Token);
        Check(pendingGrant is not null &&
              store.LinkExternalForSession(member.Id, retiredSession.Token, pendingGrant, "Yandex",
                  "synthetic-never-added-yandex").Status != ExternalLoginStatus.Linked,
            "Signing out invalidates a previously granted provider change before the binding transaction.");

        clock.Advance(TimeSpan.FromSeconds(61));
        owner.ExpireMailWaitCookie();
        await RequestCode("Yandex");
        var yandexCode = await File.ReadAllTextAsync(codeFile);
        var yandex = await owner.PostRazorAsync(settings, confirmHandler, ("LinkCode", yandexCode), ("provider", "Google"));
        Check(yandex.Status == HttpStatusCode.Redirect && yandex.Location is { IsAbsoluteUri: true } yandexLocation &&
              yandexLocation.Host is "oauth.yandex.com" or "oauth.yandex.ru" &&
              store.GetLinkedProviders(member.Id).SequenceEqual(["Google"]),
            "Yandex requires its own mailbox proof and a provider callback before any binding is recorded.");

        async Task RequestCode(string method = "Google")
        {
            var pending = await owner.PostRazorAsync(settings, "LinkProvider", ("provider", method));
            Check(pending.Status == HttpStatusCode.Redirect &&
                new Uri(owner.BaseAddress, pending.Location!).AbsolutePath == settings,
                "Linking starts with an existing-mailbox confirmation before leaving the site.");
            var confirmation = await owner.PageAsync(settings);
            Check(confirmation.QuerySelector("input[name='LinkCode']") is not null &&
                  !confirmation.DocumentElement!.OuterHtml.Contains(LinkEmail, StringComparison.Ordinal),
                "The settings confirmation shows a code form without the member's private mailbox.");
        }
    }

    private static bool IsOAuth((HttpStatusCode Status, Uri? Location, string Content) result) =>
        result.Location is { IsAbsoluteUri: true } location &&
        location.Host is "accounts.google.com" or "oauth.yandex.ru" or "oauth.yandex.com";

    private static async Task VerifyGoogleClaimsAsync(Func<Session> openBrowser, GoogleFixture provider, AccountStore store)
    {
        const string gmail = "synthetic-google-personal@gmail.com";
        var subject = new string('9', 255);
        var personal = openBrowser();
        await CompleteGoogleAsync(personal, provider, subject, gmail, verified: true, entry: "/login",
            handler: "Provider", expectedLocation: "/account", hosted: false);
        var joined = store.SignInExternal("Google", subject, null, emailIsTrusted: false);
        Check(joined is { Status: ExternalLoginStatus.SignedIn, Member.Email: gmail } &&
              personal.ReadTicket(CookieAuthenticationDefaults.AuthenticationScheme)?.Principal
                  .FindFirstValue(ClaimTypes.NameIdentifier) == joined.Member.Id,
            "Verified personal Gmail needs no hosted domain and preserves the complete 255-character Google subject.");

        // A longer subject with the same prefix must never resolve to that member by truncation.
        var oversized = openBrowser();
        await CompleteGoogleAsync(oversized, provider, subject + "0", gmail, verified: true, entry: "/login",
            handler: "Provider", expectedLocation: "/login?error=external", hosted: false);

        const string thirdPartySubject = "synthetic-google-third-party";
        var thirdParty = openBrowser();
        await CompleteGoogleAsync(thirdParty, provider, thirdPartySubject, "third-party@example.test",
            verified: true, entry: "/login", handler: "Provider", expectedLocation: "/login", hosted: false);
        Check((await thirdParty.SendAsync("/account")).Status == HttpStatusCode.Redirect &&
              store.SignInExternal("Google", thirdPartySubject, null, emailIsTrusted: false).Status ==
                  ExternalLoginStatus.EmailProofRequired,
            "Google verification alone cannot bind a third-party mailbox without a hosted domain.");
    }

    private static async Task CompleteGoogleAsync(Session browser, GoogleFixture provider, string subject, string email,
        bool verified, string entry, string handler, string expectedLocation, bool hosted = true)
    {
        var challenge = await browser.PostRazorAsync(entry, handler, ("provider", "Google"));
        Check(challenge.Status == HttpStatusCode.Redirect && challenge.Location?.Host == "accounts.google.com",
            "The real Google entry point creates a protected provider challenge.");
        await FinishGoogleAsync(browser, provider, challenge.Location!, subject, email, verified, expectedLocation, hosted);
    }

    private static async Task FinishGoogleAsync(Session browser, GoogleFixture provider, Uri challenge,
        string subject, string email, bool verified, string expectedLocation, bool hosted = true)
    {
        provider.Identity = hosted
            ? new { sub = subject, email, email_verified = verified, hd = "example.test" }
            : new { sub = subject, email, email_verified = verified };
        var parameters = QueryHelpers.ParseQuery(challenge.Query);
        Check(parameters.ContainsKey("code_challenge") && parameters.ContainsKey("state"),
            "The real OAuth challenge uses correlation and PKCE.");
        var callback = await browser.SendAsync(QueryHelpers.AddQueryString("/signin-google", new Dictionary<string, string?>
        {
            ["code"] = "fixture-authorization-code",
            ["state"] = parameters["state"].ToString()
        }));
        if (expectedLocation == "/login?error=external")
        {
            Check(callback.Status == HttpStatusCode.Redirect && callback.Location?.OriginalString == expectedLocation &&
                  browser.ReadTicket(ExternalSignIn.CookieScheme) is null &&
                  browser.ReadTicket(CookieAuthenticationDefaults.AuthenticationScheme) is null,
                "The Google callback rejects a 256-character subject without issuing either ticket.");
            return;
        }
        Check(callback.Status == HttpStatusCode.Redirect &&
              callback.Location?.OriginalString == "/login?handler=ExternalComplete",
              "The synthetic code passes through the actual Google callback.");
        var externalTicket = browser.ReadTicket(ExternalSignIn.CookieScheme);
        Check(externalTicket is not null &&
              externalTicket.Principal.Claims.Select(claim => claim.Type).SequenceEqual([ExternalSignIn.HandoffClaim]) &&
              !externalTicket.Properties.GetTokens().Any(),
            "The browser challenge carries an opaque handoff instead of Google claims or tokens.");
        var completion = await browser.SendAsync(callback.Location!.OriginalString);
        Check(completion.Status == HttpStatusCode.Redirect && completion.Location?.OriginalString == expectedLocation,
            "The actual callback resolves the expected member or email-proof outcome.");
        if (expectedLocation == "/login")
        {
            var proof = await browser.PageAsync("/login");
            var html = proof.DocumentElement!.OuterHtml;
            Check(proof.QuerySelector("input[type=checkbox][name=ConfirmLink]") is not null &&
                  !html.Contains(email, StringComparison.Ordinal) && !html.Contains(subject, StringComparison.Ordinal),
                "The mailbox-proof page requires link consent without disclosing the provider email or subject.");
        }
    }

    private sealed class Session(HttpClient client, IOptionsMonitor<CookieAuthenticationOptions> cookieOptions)
    {
        private readonly CookieContainer cookies = new();
        internal Uri BaseAddress => client.BaseAddress!;

        internal async Task<(HttpStatusCode Status, Uri? Location, string Content)> PostRazorAsync(
            string pagePath, string handler, params (string Key, string Value)[] fields)
        {
            var page = await PageAsync(pagePath);
            var forms = page.QuerySelectorAll("#main-content form");
            var form = forms.FirstOrDefault(candidate =>
                candidate.GetAttribute("action")?.Contains($"handler={handler}", StringComparison.Ordinal) == true);
            var action = form?.GetAttribute("action") ?? $"{pagePath}?handler={handler}";
            var token = (form?.QuerySelector("input[name='__RequestVerificationToken']") ??
                page.QuerySelector("input[name='__RequestVerificationToken']"))!.GetAttribute("value")!;
            var values = fields.Select(pair => new KeyValuePair<string, string>(pair.Key, pair.Value))
                .Append(new("__RequestVerificationToken", token));
            return await SendAsync(action, new FormUrlEncodedContent(values));
        }

        internal void ExpireMailWaitCookie()
        {
            // CookieContainer uses wall time. Keep this browser's one-minute quiet period in sync
            // with the fixture clock, which has already advanced by five minutes.
            foreach (Cookie cookie in cookies.GetCookies(BaseAddress))
                if (cookie.Name.EndsWith(".MailWait", StringComparison.Ordinal))
                    cookie.Expired = true;
        }

        internal AuthenticationTicket? ReadTicket(string scheme)
        {
            var options = cookieOptions.Get(scheme);
            var value = cookies.GetCookies(client.BaseAddress!)[options.Cookie.Name!]?.Value;
            return value is null ? null : options.TicketDataFormat.Unprotect(value);
        }

        internal async Task<(HttpStatusCode Status, Uri? Location, string Content)> SendAsync(string path,
            HttpContent? content = null)
        {
            var url = new Uri(client.BaseAddress!, path);
            using var request = new HttpRequestMessage(content is null ? HttpMethod.Get : HttpMethod.Post, url)
            {
                Content = content
            };
            var header = cookies.GetCookieHeader(url);
            if (header.Length != 0)
                request.Headers.Add("Cookie", header);
            using var response = await client.SendAsync(request);
            if (response.Headers.TryGetValues("Set-Cookie", out var updates))
                foreach (var update in updates)
                    cookies.SetCookies(url, update);
            return (response.StatusCode, response.Headers.Location, await response.Content.ReadAsStringAsync());
        }

        internal async Task<IDocument> PageAsync(string path)
        {
            var response = await SendAsync(path);
            Check(response.Status == HttpStatusCode.OK, "Synthetic test route returned HTML.");
            return await new HtmlParser().ParseDocumentAsync(response.Content);
        }
    }

    private sealed class GoogleFixture : HttpMessageHandler
    {
        internal object? Identity { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var address = request.RequestUri?.AbsoluteUri;
            if (address == "https://oauth2.googleapis.com/token" && request.Method == HttpMethod.Post)
            {
                var form = await request.Content!.ReadAsStringAsync(cancellationToken);
                Check(form.Contains("code=fixture-authorization-code", StringComparison.Ordinal) &&
                      form.Contains("code_verifier=", StringComparison.Ordinal),
                      "The fixture sees the authorization code and PKCE verifier.");
                return new(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new { access_token = "ephemeral-fixture-token", token_type = "Bearer" })
                };
            }
            Check(address == "https://openidconnect.googleapis.com/v1/userinfo" &&
                  request.Method == HttpMethod.Get && request.Headers.Authorization?.Parameter == "ephemeral-fixture-token",
                "Only the expected Google profile operation uses the ephemeral token.");
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(Identity) };
        }
    }

    private sealed class ForumFixture : HttpMessageHandler
    {
        private int calls;
        internal int Calls => Volatile.Read(ref calls);
        internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Reply { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            var query = QueryHelpers.ParseQuery(uri.Query);
            Check(uri.Scheme == "https" && uri.Host == "heroescommunity.com" && query["UserName"] == HiddenSource &&
                  query.Count == 2 && !request.Headers.Contains("Cookie"),
                "Only the selected public forum handle is sent by the private refresh.");
            Interlocked.Increment(ref calls);
            Started.TrySetResult();
            await Reply.Task.WaitAsync(cancellationToken);
            return new(HttpStatusCode.OK)
            {
                Content = new StringContent($"""
                    <!doctype html><title>Heroes Community - Member Profile</title>
                    <table><tr><td><b>HC UserName:</b></td><td><b>{HiddenSource}</b></td></tr>
                    <tr><td><b>Quality Count:</b> (<a href="faq.php3#red">FAQ</a>)</td>
                    <td>42 <img src="images/rta.gif"><img src="images/rta.gif"></td></tr></table>
                    """, System.Text.Encoding.UTF8, "text/html")
            };
        }
    }
}
